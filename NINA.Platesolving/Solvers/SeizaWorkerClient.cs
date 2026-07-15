#region "copyright"

/*
    Copyright © 2016 - 2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors

    This file is part of N.I.N.A. - Nighttime Imaging 'N' Astronomy.

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using NINA.Core.Utility;
using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.PlateSolving.Solvers {

    internal interface ISeizaWorkerClient {
        Task<SeizaSolveResponse> SolveAsync(
            string imagePath,
            PlateSolveParameter parameter,
            PlateSolveImageProperties imageProperties,
            CancellationToken cancellationToken);
    }

    internal sealed record SeizaWorkerOptions(string ExecutablePath, string CatalogPath, string IndexPath);

    internal static class SeizaWorkerClientProvider {
        private static readonly object Sync = new object();
        private static SeizaWorkerOptions options;
        private static SeizaWorkerClient client;

        static SeizaWorkerClientProvider() {
            AppDomain.CurrentDomain.ProcessExit += (_, _) => DisposeClient();
        }

        public static ISeizaWorkerClient Get(SeizaWorkerOptions requestedOptions) {
            lock (Sync) {
                if (client == null || options != requestedOptions) {
                    client?.Dispose();
                    options = requestedOptions;
                    client = new SeizaWorkerClient(requestedOptions);
                }
                return client;
            }
        }

        private static void DisposeClient() {
            lock (Sync) {
                client?.Dispose();
                client = null;
                options = null;
            }
        }
    }

    internal sealed class SeizaWorkerClient : ISeizaWorkerClient, IDisposable {
        internal const int ProtocolVersion = 1;
        internal const int SolveFailedErrorCode = -32010;

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions {
            PropertyNameCaseInsensitive = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private readonly SeizaWorkerOptions options;
        private readonly SemaphoreSlim requestLock = new SemaphoreSlim(1, 1);
        private readonly object processLock = new object();
        private Process process;
        private StreamWriter input;
        private StreamReader output;
        private long nextRequestId;
        private bool disposed;

        internal int StartCount { get; private set; }

        public SeizaWorkerClient(SeizaWorkerOptions options) {
            this.options = options ?? throw new ArgumentNullException(nameof(options));
        }

        public async Task<SeizaSolveResponse> SolveAsync(
            string imagePath,
            PlateSolveParameter parameter,
            PlateSolveImageProperties imageProperties,
            CancellationToken cancellationToken) {
            await requestLock.WaitAsync(cancellationToken);
            try {
                ThrowIfDisposed();
                await EnsureStartedAsync(cancellationToken);
                var request = SeizaWorkerProtocol.CreateSolveRequest(
                    Interlocked.Increment(ref nextRequestId),
                    imagePath,
                    parameter,
                    imageProperties);
                try {
                    var result = await SendRequestAsync(request, cancellationToken);
                    return result.Deserialize<SeizaSolveResponse>(JsonOptions)
                        ?? throw new SeizaProtocolException("Seiza returned an empty solve result");
                } catch (Exception) when (cancellationToken.IsCancellationRequested) {
                    StopWorker();
                    cancellationToken.ThrowIfCancellationRequested();
                    throw;
                } catch (SeizaRpcException) {
                    throw;
                } catch {
                    StopWorker();
                    throw;
                }
            } finally {
                requestLock.Release();
            }
        }

        private async Task EnsureStartedAsync(CancellationToken cancellationToken) {
            if (process != null && !process.HasExited) {
                return;
            }

            StopWorker();
            var startInfo = new ProcessStartInfo {
                FileName = options.ExecutablePath,
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            startInfo.ArgumentList.Add("worker");
            startInfo.ArgumentList.Add("--data");
            startInfo.ArgumentList.Add(options.CatalogPath);
            if (!string.IsNullOrWhiteSpace(options.IndexPath)) {
                startInfo.ArgumentList.Add("--index");
                startInfo.ArgumentList.Add(options.IndexPath);
            }

            var newProcess = new Process {
                StartInfo = startInfo,
                EnableRaisingEvents = true
            };
            Logger.Debug($"Starting persistent Seiza worker '{options.ExecutablePath}'");
            if (!newProcess.Start()) {
                newProcess.Dispose();
                throw new SeizaProtocolException("Failed to start the Seiza worker process");
            }

            process = newProcess;
            input = process.StandardInput;
            output = process.StandardOutput;
            StartCount++;
            _ = DrainStandardErrorAsync(process);

            try {
                var request = SeizaWorkerProtocol.CreateInitializeRequest(
                    Interlocked.Increment(ref nextRequestId));
                var result = await SendRequestAsync(request, cancellationToken);
                if (!result.TryGetProperty("protocolVersion", out var version)
                    || version.GetInt32() != ProtocolVersion) {
                    throw new SeizaProtocolException("Seiza worker negotiated an unexpected protocol version");
                }
            } catch {
                StopWorker();
                throw;
            }
        }

        private async Task<JsonElement> SendRequestAsync(SeizaWorkerRequest request, CancellationToken cancellationToken) {
            var workerInput = input;
            var workerOutput = output;
            var workerProcess = process;
            using var cancellationRegistration = cancellationToken.Register(StopWorker);
            var requestJson = JsonSerializer.Serialize(request, JsonOptions);
            await workerInput.WriteLineAsync(requestJson.AsMemory(), cancellationToken);
            await workerInput.FlushAsync(cancellationToken);

            var responseLine = await workerOutput.ReadLineAsync(cancellationToken);
            if (responseLine == null) {
                var exitDescription = workerProcess?.HasExited == true ? $" (exit code {workerProcess.ExitCode})" : string.Empty;
                throw new SeizaProtocolException($"Seiza worker closed stdout unexpectedly{exitDescription}");
            }

            using var document = JsonDocument.Parse(responseLine);
            var root = document.RootElement;
            if (!root.TryGetProperty("jsonrpc", out var jsonRpc)
                || jsonRpc.GetString() != "2.0") {
                throw new SeizaProtocolException("Seiza returned an invalid JSON-RPC response");
            }
            if (!root.TryGetProperty("id", out var id) || id.GetInt64() != request.Id) {
                throw new SeizaProtocolException("Seiza returned a response with an unexpected request ID");
            }
            if (root.TryGetProperty("error", out var error)) {
                var code = error.TryGetProperty("code", out var codeElement) ? codeElement.GetInt32() : 0;
                var message = error.TryGetProperty("message", out var messageElement)
                    ? messageElement.GetString()
                    : "Unknown Seiza worker error";
                throw new SeizaRpcException(code, message);
            }
            if (!root.TryGetProperty("result", out var result)) {
                throw new SeizaProtocolException("Seiza response contained neither a result nor an error");
            }
            return result.Clone();
        }

        private static async Task DrainStandardErrorAsync(Process workerProcess) {
            try {
                string line;
                while ((line = await workerProcess.StandardError.ReadLineAsync()) != null) {
                    Logger.Debug($"Seiza worker: {line}");
                }
            } catch (Exception ex) {
                Logger.Debug($"Stopped reading Seiza worker diagnostics: {ex.Message}");
            }
        }

        private void StopWorker() {
            Process workerProcess;
            lock (processLock) {
                workerProcess = process;
                process = null;
                input = null;
                output = null;
            }
            if (workerProcess == null) {
                return;
            }

            try {
                workerProcess.StandardInput.Close();
                if (!workerProcess.HasExited && !workerProcess.WaitForExit(250)) {
                    workerProcess.Kill(entireProcessTree: true);
                    workerProcess.WaitForExit(1000);
                }
            } catch (Exception ex) {
                Logger.Debug($"Failed to stop Seiza worker cleanly: {ex.Message}");
            } finally {
                workerProcess.Dispose();
            }
        }

        private void ThrowIfDisposed() {
            if (disposed) {
                throw new ObjectDisposedException(nameof(SeizaWorkerClient));
            }
        }

        public void Dispose() {
            requestLock.Wait();
            try {
                if (!disposed) {
                    disposed = true;
                    StopWorker();
                }
            } finally {
                requestLock.Release();
                requestLock.Dispose();
            }
        }
    }

    internal static class SeizaWorkerProtocol {
        public static SeizaWorkerRequest CreateInitializeRequest(long id) {
            return new SeizaWorkerRequest {
                Id = id,
                Method = "initialize",
                Params = new {
                    protocolVersion = SeizaWorkerClient.ProtocolVersion,
                    clientName = "N.I.N.A.",
                    clientVersion = CoreUtil.Version
                }
            };
        }

        public static SeizaWorkerRequest CreateSolveRequest(
            long id,
            string imagePath,
            PlateSolveParameter parameter,
            PlateSolveImageProperties imageProperties) {
            var maxStars = Math.Clamp(parameter.MaxObjects, 4, 10_000);
            if (parameter.Coordinates != null) {
                return new SeizaWorkerRequest {
                    Id = id,
                    Method = "solve",
                    Params = new {
                        imagePath,
                        mode = "hinted",
                        hint = new {
                            centerRaDeg = parameter.Coordinates.RADegrees,
                            centerDecDeg = parameter.Coordinates.Dec,
                            radiusDeg = parameter.SearchRadius,
                            scaleArcsecPerPixel = imageProperties.ArcSecPerPixel,
                            scaleTolerance = 0.2
                        },
                        detection = new {
                            maxStars
                        }
                    }
                };
            }

            var expectedScale = imageProperties.ArcSecPerPixel;
            var minimumScale = double.IsFinite(expectedScale) && expectedScale > 0
                ? Math.Max(0.01, expectedScale * 0.5)
                : 0.1;
            var maximumScale = double.IsFinite(expectedScale) && expectedScale > 0
                ? expectedScale * 2.0
                : 20.0;
            return new SeizaWorkerRequest {
                Id = id,
                Method = "solve",
                Params = new {
                    imagePath,
                    mode = "blind",
                    blind = new {
                        minScaleArcsecPerPixel = minimumScale,
                        maxScaleArcsecPerPixel = maximumScale
                    },
                    detection = new {
                        maxStars
                    }
                }
            };
        }
    }

    internal sealed class SeizaWorkerRequest {
        [JsonPropertyName("jsonrpc")]
        public string Jsonrpc { get; } = "2.0";

        [JsonPropertyName("id")]
        public long Id { get; init; }

        [JsonPropertyName("method")]
        public string Method { get; init; }

        [JsonPropertyName("params")]
        public object Params { get; init; }
    }

    internal sealed class SeizaSolveResponse {
        public SeizaSkyCoordinate Center { get; set; }
        public double PixelScaleArcsecPerPixel { get; set; }
        public double RadiusDeg { get; set; }
        public SeizaWcs Wcs { get; set; }
    }

    internal sealed class SeizaSkyCoordinate {
        public double RaDeg { get; set; }
        public double DecDeg { get; set; }
    }

    internal sealed class SeizaWcs {
        public double[] Crval { get; set; }
        public double[] Crpix { get; set; }
        public double[][] Cd { get; set; }
    }

    internal class SeizaProtocolException : Exception {
        public SeizaProtocolException(string message) : base(message) {
        }
    }

    internal sealed class SeizaRpcException : SeizaProtocolException {
        public SeizaRpcException(int code, string message) : base(message) {
            Code = code;
        }

        public int Code { get; }
    }
}