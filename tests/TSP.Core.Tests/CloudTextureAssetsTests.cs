using System;
using System.IO;
using TSP.Core.Clouds;
using TSP.Core.World;
using Xunit;

namespace TSP.Core.Tests;

public sealed class CloudTextureAssetsTests
{
    private static CloudProfile SmallEarthLike() => new()
    {
        Weather = CloudWeatherStyle.EarthLike,
        Seed = 7,
        WeatherWidth = 512,
    };

    [Fact]
    public void CreateIsDeterministicAndFillsEveryChannel()
    {
        CloudProfile profile = SmallEarthLike();
        CloudWeatherTexture a = CloudTextureAssets.Create(profile, 512);
        CloudWeatherTexture b = CloudTextureAssets.Create(profile, 512);

        Assert.Equal(512, a.Width);
        Assert.Equal(256, a.Height);
        Assert.Equal(a.Rgba.Length, b.Rgba.Length);
        Assert.True(a.Rgba.AsSpan().SequenceEqual(b.Rgba));

        byte minR = 255, maxR = 0;
        for (int i = 0; i < a.Width * a.Height; i++)
        {
            int o = i * 4;
            byte r = a.Rgba[o];
            if (r < minR) minR = r;
            if (r > maxR) maxR = r;
        }

        // There must be clear sky and solid overcast somewhere on the planet.
        Assert.True(minR < 26, $"coverage never gets clear (min {minR})");
        Assert.True(maxR > 200, $"coverage never gets overcast (max {maxR})");
    }

    [Fact]
    public void EquirectangularSeamIsContinuous()
    {
        CloudWeatherTexture map = CloudTextureAssets.Create(SmallEarthLike(), 512);
        int width = map.Width;
        int height = map.Height;

        double total = 0.0;
        int count = 0;
        for (int y = 0; y < height; y++)
        {
            int left = (y * width) * 4;
            int right = ((y * width) + (width - 1)) * 4;
            total += Math.Abs(map.Rgba[left] - map.Rgba[right]);
            count++;
        }

        double meanDiff = total / count;
        Assert.True(meanDiff < 12.0, $"longitude seam jumps by {meanDiff:F2}/255 on average");
    }

    [Fact]
    public void EarthLikeBandsGiveItczMoreCloudThanSubtropics()
    {
        CloudWeatherTexture map = CloudTextureAssets.Create(SmallEarthLike(), 512);
        double equator = MeanCoverageBand(map, 0.0, 6.0);
        double subtropics = MeanCoverageBand(map, 20.0, 30.0);
        Assert.True(equator > subtropics + 0.04,
            $"ITCZ mean {equator:F3} should exceed the subtropical dry belt {subtropics:F3}");
    }

    private static double MeanCoverageBand(CloudWeatherTexture map, double latFromDeg, double latToDeg)
    {
        int width = map.Width;
        int height = map.Height;
        double sum = 0.0;
        int count = 0;
        for (int y = 0; y < height; y++)
        {
            double lat = (0.5 - ((y + 0.5) / height)) * 180.0;
            double absLat = Math.Abs(lat);
            if (absLat < latFromDeg || absLat > latToDeg)
                continue;
            for (int x = 0; x < width; x++)
            {
                sum += map.Rgba[((y * width) + x) * 4] / 255.0;
                count++;
            }
        }

        return count > 0 ? sum / count : 0.0;
    }

    [Fact]
    public void LoadOrCreateCachesAndRebuildsOnFingerprintChange()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "cloud-weather-test");
        if (Directory.Exists(directory))
            Directory.Delete(directory, recursive: true);
        try
        {
            CloudProfile profile = SmallEarthLike();
            CloudWeatherTexture first = CloudTextureAssets.LoadOrCreate(directory, profile, 256, out bool createdFirst);
            Assert.True(createdFirst);
            Assert.True(File.Exists(Path.Combine(directory, "weather-256.png")));
            Assert.True(File.Exists(Path.Combine(directory, "weather-256.meta")));

            CloudWeatherTexture second = CloudTextureAssets.LoadOrCreate(directory, profile, 256, out bool createdSecond);
            Assert.False(createdSecond);
            Assert.Equal(first.Width, second.Width);
            Assert.True(first.Rgba.AsSpan().SequenceEqual(second.Rgba));

            CloudProfile otherSeed = new() { Weather = CloudWeatherStyle.EarthLike, Seed = 99, WeatherWidth = 512 };
            CloudWeatherTexture third = CloudTextureAssets.LoadOrCreate(directory, otherSeed, 256, out bool createdThird);
            Assert.True(createdThird);
            Assert.False(first.Rgba.AsSpan().SequenceEqual(third.Rgba));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void WeatherStylesAreDistinctAndNoneIsEmpty()
    {
        CloudWeatherTexture none = CloudTextureAssets.Create(new CloudProfile { Weather = CloudWeatherStyle.None }, 128);
        for (int i = 0; i < none.Rgba.Length; i += 4)
            Assert.Equal(0, none.Rgba[i]);

        CloudWeatherTexture banded = CloudTextureAssets.Create(
            new CloudProfile { Weather = CloudWeatherStyle.Banded, Seed = 3 }, 128);
        CloudWeatherTexture uniform = CloudTextureAssets.Create(
            new CloudProfile { Weather = CloudWeatherStyle.Uniform, Seed = 3 }, 128);
        Assert.False(banded.Rgba.AsSpan().SequenceEqual(uniform.Rgba));
    }

    [Fact]
    public void TulthCarriesACloudProfileAndAirlessBodiesDoNot()
    {
        StarSystem system = TolarSystem.Create();
        CelestialBody tulth = system.Require("tulth");
        Assert.True(tulth.Clouds.Enabled);
        Assert.Equal(CloudWeatherStyle.EarthLike, tulth.Clouds.Weather);
        Assert.True(tulth.Clouds.BottomAltitude > 0.0);
        Assert.True(tulth.Clouds.TopAltitude > tulth.Clouds.BottomAltitude);
        Assert.True(tulth.Clouds.TopAltitude < tulth.Atmosphere.TopAltitude);
        tulth.Clouds.Validate();

        Assert.False(system.Require("tunar").Clouds.Enabled);
        Assert.False(system.Require("tolar").Clouds.Enabled);
        Assert.False(CloudProfile.None.Enabled);
    }

    [Fact]
    public void ProfileValidationRejectsInvertedOrOutOfAtmosphereDecks()
    {
        Assert.Throws<InvalidOperationException>(() =>
            new CloudProfile { BottomAltitude = 5000.0, TopAltitude = 1000.0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new CloudProfile { BottomAltitude = 1000.0, TopAltitude = 95000.0 }.Validate());
        Assert.Throws<InvalidOperationException>(() =>
            new CloudProfile { ShapeTiling = 1000.0 }.Validate());
    }
}
