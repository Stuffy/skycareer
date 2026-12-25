using SkyCareer.Domain;

namespace SkyCareer.Sim;

/// <summary>Kinds of objects the simulator can list; people have no kind of their own but can be spawned by title.</summary>
public enum SimObjectKind { All, Boat, GroundVehicle, Animal }

/// <summary>A title the simulator can spawn, with one of its liveries (empty for simple objects).</summary>
public sealed record SimObjectTitle(string Title, string Livery);

/// <summary>Where and how to place an object. On the ground (or water) the simulator picks the height itself.</summary>
public sealed record SimObjectPlacement(GeoPosition Position, double HeadingTrueDeg = 0, bool OnGround = true, double AltitudeFt = 0);

/// <summary>An object this app put into the world; <see cref="Id"/> is the simulator's object id.</summary>
public sealed record SpawnedObject(uint Id, string Title, SimObjectPlacement Placement);

/// <summary>What the simulator reports about a spawned object. The details are null when it doesn't have those variables.</summary>
public sealed record SimObjectState(GeoPosition Position, double AltitudeFt)
{
    public double? GroundAltitudeFt { get; init; }
    public bool? OnGround { get; init; }
    public double? PitchDeg { get; init; }
    public double? BankDeg { get; init; }
    /// <summary>SimConnect SURFACE TYPE under the object (2 = water).</summary>
    public int? SurfaceType { get; init; }
}

/// <summary>Puts objects (boats, vehicles, people) into the simulator's world. Only the SimConnect source implements it.</summary>
public interface ISimObjectSpawner
{
    /// <summary>Objects spawned over the current connection that weren't removed again.</summary>
    IReadOnlyList<SpawnedObject> Spawned { get; }

    /// <summary>Titles the simulator can spawn, as far as it lists them.</summary>
    Task<IReadOnlyList<SimObjectTitle>> ListObjectsAsync(SimObjectKind kind, CancellationToken ct = default);

    /// <summary>Creates an object; throws when the simulator rejects the title or the place.</summary>
    Task<SpawnedObject> SpawnAsync(string title, SimObjectPlacement placement, string livery = "", CancellationToken ct = default);

    /// <summary>Reads an object's state; throws when the simulator no longer has it.</summary>
    Task<SimObjectState> ReadObjectAsync(uint id, CancellationToken ct = default);

    /// <summary>Holds an object at its place (vehicles roll away otherwise); its height still follows the ground.</summary>
    Task FreezeAsync(uint id, CancellationToken ct = default);

    /// <summary>Removes an object this connection created.</summary>
    Task RemoveAsync(uint id, CancellationToken ct = default);
}
