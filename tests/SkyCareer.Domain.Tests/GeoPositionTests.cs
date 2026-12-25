namespace SkyCareer.Domain.Tests;

public class GeoPositionTests
{
    [Theory]
    [InlineData(50, 8, 0, 10)]
    [InlineData(50, 8, 235, 120)]
    [InlineData(-18.5, 179.9, 90, 30)]
    [InlineData(64, -179.95, 270, 15)]
    public void Toward_is_the_inverse_of_course_and_distance(double lat, double lon, double course, double nm)
    {
        var from = new GeoPosition(lat, lon);
        var to = from.Toward(course, nm);
        Assert.Equal(nm, from.DistanceNmTo(to), 3);
        Assert.Equal(0, Math.IEEERemainder(from.InitialCourseTo(to) - course, 360), 3);
        Assert.InRange(to.Longitude, -180, 180);
    }
}
