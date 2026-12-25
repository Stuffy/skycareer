using SkyCareer.Domain.World;

namespace SkyCareer.Domain.Tests;

public class LandMaskTests
{
    [Theory]
    [InlineData(48.35, 11.79, true)]      // Munich
    [InlineData(39.86, -104.67, true)]    // Denver
    [InlineData(-25.0, 134.0, true)]      // Australia
    [InlineData(-89.0, 0.0, true)]        // Antarctica
    [InlineData(54.18, 7.89, true)]       // Heligoland, a small island
    [InlineData(54.3, 7.0, false)]        // German Bight
    [InlineData(40.0, -40.0, false)]      // Atlantic
    [InlineData(0.0, 179.999, false)]     // Pacific at the date line
    [InlineData(0.0, -180.0, false)]
    [InlineData(44.0, -87.0, false)]      // Lake Michigan
    [InlineData(42.0, 51.0, false)]       // Caspian Sea
    [InlineData(38.6, 13.1, false)]       // north of Palermo
    public void Knows_land_from_water(double lat, double lon, bool land) =>
        Assert.Equal(land, LandMask.Default.IsLand(new GeoPosition(lat, lon)));

    [Fact]
    public void A_margin_keeps_away_from_the_coast()
    {
        var offPalermo = new GeoPosition(38.30, 13.10);   // about 5 nm north of the coast
        Assert.True(LandMask.Default.IsAll(false, offPalermo, 1));
        Assert.False(LandMask.Default.IsAll(false, offPalermo, 12));
        Assert.True(LandMask.Default.IsAll(true, new GeoPosition(48.35, 11.79), 20));
        Assert.False(LandMask.Default.IsAll(false, new GeoPosition(54.18, 7.80), 5));   // Heligoland next to it
    }
}
