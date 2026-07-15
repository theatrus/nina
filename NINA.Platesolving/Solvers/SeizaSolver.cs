#region "copyright"

/*
    Copyright © 2016 - 2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors

    This file is part of N.I.N.A. - Nighttime Imaging 'N' Astronomy.

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Locale;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Core.Utility.Extensions;
using NINA.Image.FileFormat;
using NINA.Image.Interfaces;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace NINA.PlateSolving.Solvers {

    internal sealed class SeizaSolver : BaseSolver {
        internal sealed class SeizaValidationFailedException : Exception {
            public SeizaValidationFailedException(string reason) : base($"Seiza validation failed: {reason}") {
            }
        }

        private readonly string executablePath;
        private readonly string catalogPath;
        private readonly string indexPath;
        private readonly ISeizaWorkerClient workerClient;

        public SeizaSolver(string executablePath, string catalogPath, string indexPath)
            : this(
                executablePath,
                catalogPath,
                indexPath,
                SeizaWorkerClientProvider.Get(new SeizaWorkerOptions(executablePath, catalogPath, indexPath))) {
        }

        internal SeizaSolver(
            string executablePath,
            string catalogPath,
            string indexPath,
            ISeizaWorkerClient workerClient) {
            this.executablePath = executablePath;
            this.catalogPath = catalogPath;
            this.indexPath = indexPath;
            this.workerClient = workerClient;
        }

        protected override void EnsureSolverValid(PlateSolveParameter parameter) {
            if (string.IsNullOrWhiteSpace(executablePath)) {
                throw new SeizaValidationFailedException("executable location is missing");
            }
            if (!File.Exists(executablePath)) {
                throw new SeizaValidationFailedException($"executable was not found at {executablePath}");
            }
            if (string.IsNullOrWhiteSpace(catalogPath)) {
                throw new SeizaValidationFailedException("star catalog location is missing");
            }
            if (!File.Exists(catalogPath)) {
                throw new SeizaValidationFailedException($"star catalog was not found at {catalogPath}");
            }
            if (!string.IsNullOrWhiteSpace(indexPath) && !File.Exists(indexPath)) {
                throw new SeizaValidationFailedException($"blind index was not found at {indexPath}");
            }
        }

        protected override async Task<PlateSolveResult> SolveAsyncImpl(
            IImageData source,
            PlateSolveParameter parameter,
            PlateSolveImageProperties imageProperties,
            IProgress<ApplicationStatus> progress,
            CancellationToken cancelToken) {
            var result = new PlateSolveResult { Success = false };
            string imagePath = null;
            try {
                if (source.MetaData.Target.Coordinates == null || double.IsNaN(source.MetaData.Target.Coordinates.RA)) {
                    source.MetaData.Target.Coordinates = source.MetaData.Telescope.Coordinates;
                }

                imagePath = await PrepareAndSaveImage(source, cancelToken);
                progress?.Report(new ApplicationStatus { Status = Loc.Instance["LblSolving"] });

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancelToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(10));
                var response = await workerClient.SolveAsync(imagePath, parameter, imageProperties, timeout.Token);
                result = CreatePlateSolveResult(response);
            } catch (SeizaRpcException ex) when (ex.Code == SeizaWorkerClient.SolveFailedErrorCode) {
                Logger.Info($"Seiza plate solve failed: {ex.Message}");
            } catch (OperationCanceledException) {
                if (!cancelToken.IsCancellationRequested) {
                    Logger.Error("Seiza plate solver timed out after 10 minutes");
                }
            } finally {
                progress?.Report(new ApplicationStatus { Status = string.Empty });

                var filePrefix = FAILED_FILENAME;
                if (!string.IsNullOrWhiteSpace(source?.MetaData?.Target?.Name)) {
                    filePrefix += $".{CoreUtil.ReplaceAllInvalidFilenameChars(source.MetaData.Target.Name)}";
                }
                if (parameter.Coordinates == null) {
                    filePrefix += ".blind";
                }
                if (imagePath != null && File.Exists(imagePath)) {
                    MoveOrDeleteFile(result, imagePath, filePrefix, cancelToken);
                }
            }
            return result;
        }

        internal static PlateSolveResult CreatePlateSolveResult(SeizaSolveResponse response) {
            if (response?.Center == null
                || response.Wcs?.Crval?.Length != 2
                || response.Wcs.Crpix?.Length != 2
                || response.Wcs.Cd?.Length != 2
                || response.Wcs.Cd[0]?.Length != 2
                || response.Wcs.Cd[1]?.Length != 2) {
                throw new SeizaProtocolException("Seiza returned an incomplete WCS solution");
            }

            var wcs = new WorldCoordinateSystem(
                response.Wcs.Crval[0],
                response.Wcs.Crval[1],
                response.Wcs.Crpix[0],
                response.Wcs.Crpix[1],
                response.Wcs.Cd[0][0],
                response.Wcs.Cd[0][1],
                response.Wcs.Cd[1][0],
                response.Wcs.Cd[1][1]);

            return new PlateSolveResult {
                Success = true,
                Coordinates = new Coordinates(
                    response.Center.RaDeg,
                    response.Center.DecDeg,
                    Epoch.J2000,
                    Coordinates.RAType.Degrees),
                Pixscale = response.PixelScaleArcsecPerPixel,
                Radius = response.RadiusDeg,
                PositionAngle = 360 - (wcs.Rotation - 180),
                Flipped = !wcs.Flipped
            };
        }

        private async Task<string> PrepareAndSaveImage(IImageData source, CancellationToken cancelToken) {
            var fileSaveInfo = new FileSaveInfo {
                FilePath = WORKING_DIRECTORY,
                FilePattern = Path.GetRandomFileName(),
                FileType = FileTypeEnum.FITS
            };
            return await source.SaveToDisk(fileSaveInfo, cancelToken, forceFileType: true);
        }

        private void MoveOrDeleteFile(PlateSolveResult result, string file, string movedFilePrefix, CancellationToken cancelToken) {
            try {
                if (!result.Success && !cancelToken.IsCancellationRequested) {
                    if (File.Exists(file)) {
                        var destination = Path.Combine(FAILED_DIRECTORY, $"{movedFilePrefix}.{Path.GetExtension(file)}");
                        if (File.Exists(destination)) {
                            File.Delete(destination);
                        }
                        File.Move(file, destination);
                    }
                } else {
                    File.Delete(file);
                }
            } catch (Exception ex) {
                Logger.Error(ex);
            }
        }
    }
}