using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Loading;

namespace SkyCareer.Missions.Generation;

/// <summary>
/// The planned fuel of a job, the same for the offer and the load sheet rebuilt later from the contract: the mission
/// type's flight rules, an alternate for IFR and, on a search, extra time for the search pattern and the work on scene.
/// </summary>
public static class MissionFuel
{
    /// <summary>Time over the target: orbiting, a closer look, landing or hovering for a pick-up.</summary>
    public const double OnSceneMinutes = 15;

    /// <summary>A flown search pattern is longer than the ideal track (turns, overlaps, a second look).</summary>
    public const double SearchTrackFactor = 1.25;

    public static FuelPlan Plan(MissionType type, AircraftProfile aircraft, double distanceNm, double? searchTrackNm = null)
    {
        var rules = type.FlightRules == FlightRulesRequirement.Vfr ? FlightRules.Vfr : FlightRules.Ifr;
        return FuelPlanner.Plan(aircraft, distanceNm, rules, rules == FlightRules.Ifr ? Math.Min(100, distanceNm * 0.3) : 0,
            extraMinutes: SearchMinutes(type, aircraft, searchTrackNm));
    }

    /// <summary>
    /// Extra minutes of a search on top of the trip: the search track is part of the job's distance but flown slower than
    /// cruise and with detours, plus <see cref="OnSceneMinutes"/>. Zero for other jobs.
    /// </summary>
    public static double SearchMinutes(MissionType type, AircraftProfile aircraft, double? searchTrackNm)
    {
        if (type.Search is not { } rule || searchTrackNm is not > 0 || aircraft.CruiseKtas <= 0) return 0;
        double track = searchTrackNm.Value;
        double speed = Math.Min(aircraft.CruiseKtas, rule.SpeedKt);
        double flown = track * SearchTrackFactor / speed * 60, planned = track * 1.05 / aircraft.CruiseKtas * 60;
        return Math.Max(0, flown - planned) + OnSceneMinutes;
    }
}
