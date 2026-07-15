#region "copyright"

/*
    Copyright © 2016 - 2026 Stefan Berg <isbeorn86+NINA@googlemail.com> and the N.I.N.A. contributors

    This file is part of N.I.N.A. - Nighttime Imaging 'N' Astronomy.

    This Source Code Form is subject to the terms of the Mozilla Public
    License, v. 2.0. If a copy of the MPL was not distributed with this
    file, You can obtain one at http://mozilla.org/MPL/2.0/.
*/

#endregion "copyright"

using FluentAssertions;
using Moq;
using NINA.Astrometry;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.PlateSolving;
using NINA.PlateSolving.Solvers;
using System.Text.Json;

namespace NINA.Test.PlateSolving {

    [TestFixture]
    public class SeizaWorkerProtocolBehaviorTest {

        [Test]
        public void InitializeRequest_UsesVersionedJsonRpcContract() {
            var request = SeizaWorkerProtocol.CreateInitializeRequest(17);

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(request));
            var root = json.RootElement;
            root.GetProperty("jsonrpc").GetString().Should().Be("2.0");
            root.GetProperty("id").GetInt64().Should().Be(17);
            root.GetProperty("method").GetString().Should().Be("initialize");
            root.GetProperty("params").GetProperty("protocolVersion").GetInt32()
                .Should().Be(SeizaWorkerClient.ProtocolVersion);
        }

        [Test]
        public void HintedSolveRequest_SendsOnlyFitsPathAndNinaSolveHints() {
            var parameter = CreateParameter(new Coordinates(Angle.ByDegree(187.5), Angle.ByDegree(-22.25), Epoch.J2000));
            var properties = CreateImageProperties(parameter, 3000, 2000);

            var request = SeizaWorkerProtocol.CreateSolveRequest(2, @"C:\NINA\PlateSolver\image.fits", parameter, properties);

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(request));
            var solve = json.RootElement.GetProperty("params");
            solve.GetProperty("imagePath").GetString().Should().Be(@"C:\NINA\PlateSolver\image.fits");
            solve.GetProperty("mode").GetString().Should().Be("hinted");
            solve.GetProperty("hint").GetProperty("centerRaDeg").GetDouble().Should().BeApproximately(187.5, 1e-10);
            solve.GetProperty("hint").GetProperty("centerDecDeg").GetDouble().Should().BeApproximately(-22.25, 1e-10);
            solve.GetProperty("hint").GetProperty("scaleArcsecPerPixel").GetDouble()
                .Should().BeApproximately(properties.ArcSecPerPixel, 1e-10);
            solve.GetProperty("detection").GetProperty("maxStars").GetInt32().Should().Be(150);
        }

        [Test]
        public void BlindSolveRequest_ConstrainsScaleAroundKnownOptics() {
            var parameter = CreateParameter(null);
            var properties = CreateImageProperties(parameter, 3000, 2000);

            var request = SeizaWorkerProtocol.CreateSolveRequest(3, @"C:\NINA\PlateSolver\image.fits", parameter, properties);

            using var json = JsonDocument.Parse(JsonSerializer.Serialize(request));
            var solve = json.RootElement.GetProperty("params");
            var blind = solve.GetProperty("blind");
            solve.GetProperty("mode").GetString().Should().Be("blind");
            blind.GetProperty("minScaleArcsecPerPixel").GetDouble()
                .Should().BeApproximately(properties.ArcSecPerPixel * 0.5, 1e-10);
            blind.GetProperty("maxScaleArcsecPerPixel").GetDouble()
                .Should().BeApproximately(properties.ArcSecPerPixel * 2.0, 1e-10);
        }

        [Test]
        public void SolveResponse_MapsFitsWcsToNinaResultConventions() {
            var response = new SeizaSolveResponse {
                Center = new SeizaSkyCoordinate { RaDeg = 201.5, DecDeg = -43.25 },
                PixelScaleArcsecPerPixel = 0.972,
                RadiusDeg = 0.4,
                Wcs = new SeizaWcs {
                    Crval = new[] { 201.5, -43.25 },
                    Crpix = new[] { 150.0, 100.0 },
                    Cd = new[] {
                        new[] { -0.00027, 0.0 },
                        new[] { 0.0, 0.00027 }
                    }
                }
            };

            var result = SeizaSolver.CreatePlateSolveResult(response);

            result.Success.Should().BeTrue();
            result.Coordinates.RADegrees.Should().BeApproximately(201.5, 1e-10);
            result.Coordinates.Dec.Should().BeApproximately(-43.25, 1e-10);
            result.Pixscale.Should().BeApproximately(0.972, 1e-10);
            result.Radius.Should().BeApproximately(0.4, 1e-10);
            result.PositionAngle.Should().BeApproximately(180, 1e-10);
            result.Flipped.Should().BeTrue();
        }

        [Test]
        [Category("Integration")]
        public async Task WorkerClient_ReusesOneProcessForTwoRealFitsSolves() {
            var executable = Environment.GetEnvironmentVariable("SEIZA_TEST_EXECUTABLE");
            var catalog = Environment.GetEnvironmentVariable("SEIZA_TEST_CATALOG");
            var image = Environment.GetEnvironmentVariable("SEIZA_TEST_FITS");
            if (string.IsNullOrWhiteSpace(executable)
                || string.IsNullOrWhiteSpace(catalog)
                || string.IsNullOrWhiteSpace(image)) {
                Assert.Ignore("Set SEIZA_TEST_EXECUTABLE, SEIZA_TEST_CATALOG, and SEIZA_TEST_FITS to run this integration test");
            }

            var parameter = new PlateSolveParameter {
                FocalLength = 600,
                PixelSize = 3.95,
                Binning = 1,
                SearchRadius = 2,
                MaxObjects = 500,
                Coordinates = new Coordinates(Angle.ByDegree(10.66661), Angle.ByDegree(41.26876), Epoch.J2000)
            };
            var properties = CreateImageProperties(parameter, 3840, 2160);
            using var client = new SeizaWorkerClient(new SeizaWorkerOptions(executable, catalog, null));

            var first = await client.SolveAsync(image, parameter, properties, CancellationToken.None);
            var second = await client.SolveAsync(image, parameter, properties, CancellationToken.None);

            first.Center.RaDeg.Should().BeApproximately(10.66661, 0.02);
            first.Center.DecDeg.Should().BeApproximately(41.26876, 0.02);
            first.PixelScaleArcsecPerPixel.Should().BeApproximately(1.3581, 0.01);
            second.Center.RaDeg.Should().BeApproximately(first.Center.RaDeg, 1e-10);
            second.Center.DecDeg.Should().BeApproximately(first.Center.DecDeg, 1e-10);
            client.StartCount.Should().Be(1);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20));
            Func<Task> cancelSolve = async () => await client.SolveAsync(image, parameter, properties, cancellation.Token);
            await cancelSolve.Should().ThrowAsync<OperationCanceledException>();

            var afterCancellation = await client.SolveAsync(image, parameter, properties, CancellationToken.None);
            afterCancellation.Center.RaDeg.Should().BeApproximately(first.Center.RaDeg, 1e-10);
            client.StartCount.Should().Be(2);
        }

        private static PlateSolveParameter CreateParameter(Coordinates coordinates) {
            return new PlateSolveParameter {
                FocalLength = 600,
                PixelSize = 3.76,
                Binning = 1,
                SearchRadius = 5,
                MaxObjects = 150,
                Coordinates = coordinates
            };
        }

        private static PlateSolveImageProperties CreateImageProperties(PlateSolveParameter parameter, int width, int height) {
            var imageData = new Mock<IImageData>();
            imageData.SetupGet(x => x.Properties).Returns(new ImageProperties(width, height, 16, false, 0, 0));
            return PlateSolveImageProperties.Create(parameter, imageData.Object);
        }
    }
}