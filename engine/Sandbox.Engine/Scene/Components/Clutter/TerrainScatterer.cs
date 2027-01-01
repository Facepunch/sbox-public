using Sandbox.Utility;
using System.Text.Json.Serialization;

namespace Sandbox.Clutter;

/// <summary>
/// Maps an clutter entry to a slope angle range.
/// </summary>
[Expose]
public class SlopeMapping
{
	/// <summary>
	/// Minimum slope angle (degrees) for this entry.
	/// </summary>
	[Property, Range( 0, 90 )]
	public float MinAngle { get; set; } = 0f;

	/// <summary>
	/// Maximum slope angle (degrees) for this entry.
	/// </summary>
	[Property, Range( 0, 90 )]
	public float MaxAngle { get; set; } = 45f;

	/// <summary>
	/// Which clutter entry to use for this slope range.
	/// </summary>
	[Property]
	[Title( "Entry" )]
	[Editor( "ClutterEntryPicker" )]
	public int EntryIndex { get; set; } = 0;

	public override int GetHashCode() => HashCode.Combine( MinAngle, MaxAngle, EntryIndex );
}

/// <summary>
/// Scatterer that filters and selects assets based on the slope angle of the surface.
/// Useful for placing different vegetation or rocks on flat vs steep terrain.
/// </summary>
[Expose]
public class SlopeScatterer : Scatterer
{
	/// <summary>
	/// Scale range for spawned objects.
	/// </summary>
	[Property]
	public RangedFloat Scale { get; set; } = new RangedFloat( 0.8f, 1.2f );

	/// <summary>
	/// Points per square meter (density).
	/// </summary>
	[Property, Range( 0.001f, 10f )]
	public float Density { get; set; } = 0.1f;

	/// <summary>
	/// Offset from ground surface.
	/// </summary>
	[Property, Group( "Placement" )]
	public float HeightOffset { get; set; } = 0f;

	/// <summary>
	/// Align objects to surface normal.
	/// </summary>
	[Property, Group( "Placement" )]
	public bool AlignToNormal { get; set; } = false;

	/// <summary>
	/// Define which entries spawn at which slope angles.
	/// </summary>
	[Property, Group( "Slope Mappings" )]
	public List<SlopeMapping> Mappings { get; set; } = new();

	/// <summary>
	/// Use random clutter entry if no slope mapping matches.
	/// </summary>
	[Property]
	public bool UseFallback { get; set; } = true;

	protected override List<ClutterInstance> Generate( BBox bounds, ClutterDefinition clutter, Scene scene = null )
	{
		scene ??= Game.ActiveScene;
		if ( scene == null || clutter == null || clutter.IsEmpty )
			return [];

		var pointCount = CalculatePointCount( bounds, Density );
		var points = JitteredGridPoints( bounds, pointCount );
		var instances = new List<ClutterInstance>( points.Length );

		if ( points.Length == 0 )
			return instances;

		var sceneBounds = GetSceneBounds( scene );
		using var pooledTraces = RentGroundTraces( scene, points, sceneBounds );

		foreach ( var trace in pooledTraces.Span )
		{
			if ( !trace.Hit )
				continue;

			// Calculate slope angle
			var normal = trace.Normal;
			var slopeAngle = Vector3.GetAngle( Vector3.Up, normal );

			var entry = GetEntryForSlope( clutter, slopeAngle );
			if ( entry == null )
			{
				if ( UseFallback )
				{
					entry = GetRandomEntry( clutter );
				}
				if ( entry == null )
					continue;
			}

			// Setup transform
			var scale = Random.Float( Scale.Min, Scale.Max );
			var yaw = Random.Float( 0f, 360f );
			var rotation = AlignToNormal
				? GetAlignedRotation( normal, yaw )
				: Rotation.FromYaw( yaw );

			var position = trace.HitPosition + normal * HeightOffset;

			instances.Add( new ClutterInstance
			{
				Transform = new Transform( position, rotation, scale ),
				Entry = entry
			} );
		}

		return instances;
	}

	/// <summary>
	/// Finds an entry that matches the given slope angle based on mappings.
	/// </summary>
	private ClutterEntry GetEntryForSlope( ClutterDefinition clutter, float slopeAngle )
	{
		if ( Mappings is null or { Count: 0 } )
			return GetRandomEntry( clutter );

		var matchCount = 0;
		foreach ( var m in Mappings )
		{
			if ( slopeAngle >= m.MinAngle && slopeAngle <= m.MaxAngle )
				matchCount++;
		}

		if ( matchCount is 0 )
			return null;

		// Pick a random index within matching mappings
		var randomIndex = Random.Int( 0, matchCount - 1 );
		var currentIndex = 0;

		foreach ( var m in Mappings )
		{
			if ( slopeAngle >= m.MinAngle && slopeAngle <= m.MaxAngle )
			{
				if ( currentIndex == randomIndex )
				{
					if ( m.EntryIndex >= 0 && m.EntryIndex < clutter.Entries.Count )
					{
						var entry = clutter.Entries[m.EntryIndex];
						if ( entry?.HasAsset is true )
							return entry;
					}
					break;
				}
				currentIndex++;
			}
		}

		return null;
	}
}

/// <summary>
/// Maps a terrain material to a list of clutter entries that can spawn on it.
/// </summary>
[Expose]
public class TerrainMaterialMapping
{
	/// <summary>
	/// The terrain material to match.
	/// </summary>
	[Property]
	public TerrainMaterial Material { get; set; }

	/// <summary>
	/// Indices of clutter entries that can spawn on this material.
	/// </summary>
	[Property]
	[Title( "Entry Indices" )]
	public List<int> EntryIndices { get; set; } = [];

	/// <summary>
	/// How much of the scatterer's density this material gets.
	/// </summary>
	[Property, Range( 0f, 1f )]
	public float Density { get; set; } = 1f;

	public override int GetHashCode()
	{
		var hash = new HashCode();
		hash.Add( Material?.GetHashCode() ?? 0 );
		hash.Add( Density );
		foreach ( var index in EntryIndices )
			hash.Add( index );
		return hash.ToHashCode();
	}
}

/// <summary>
/// Scatterer that selects assets based on the terrain material at the hit position.
/// Useful for placing different vegetation on different terrain textures (grass, dirt, rock, etc).
/// </summary>
[Expose]
public class TerrainMaterialScatterer : Scatterer
{
	/// <summary>
	/// Scale range for spawned objects.
	/// </summary>
	[Property]
	public RangedFloat Scale { get; set; } = new RangedFloat( 0.8f, 1.2f );

	/// <summary>
	/// Points per square meter (density).
	/// </summary>
	[Property, Range( 0.001f, 10f )]
	public float Density { get; set; } = 0.1f;

	/// <summary>
	/// Offset from ground surface.
	/// </summary>
	[Property, Group( "Placement" )]
	public float HeightOffset { get; set; } = 0f;

	/// <summary>
	/// Align objects to surface normal.
	/// </summary>
	[Property, Group( "Placement" )]
	public bool AlignToNormal { get; set; } = false;

	/// <summary>
	/// Apply random rotation around vertical axis.
	/// </summary>
	[Property, Group( "Placement" )]
	public bool RandomYaw { get; set; } = true;

	/// <summary>
	/// Only grow on the terrain that the clutter is on a child of, and not on others with the same materials. It grows nowhere without one.
	/// </summary>
	[Property, Group( "Placement" )]
	public bool ParentTerrainOnly { get; set; }

	/// <summary>
	/// About how much of the ground clutter grows on. Below 1 it grows in patches that thin out at their edges, with
	/// clearings between them.
	/// </summary>
	[Property, Group( "Patches" ), Range( 0f, 1f )]
	public float Coverage { get; set; } = 1f;

	/// <summary>
	/// About how far it is from one patch to the next.
	/// </summary>
	[Property, Group( "Patches" ), HideIf( nameof( Coverage ), 1f )]
	public float PatchSize { get; set; } = 4000f;

	/// <summary>
	/// Where the patches are. Clutter with the same size and seed shares its patches, like bushes among trees.
	/// </summary>
	[Property, Group( "Patches" ), HideIf( nameof( Coverage ), 1f )]
	public int PatchSeed { get; set; }

	/// <summary>
	/// Grow between the patches instead of in them, like grass that thins out under trees.
	/// </summary>
	[Property, Group( "Patches" ), HideIf( nameof( Coverage ), 1f )]
	public bool BetweenPatches { get; set; }

	/// <summary>
	/// Define which entries spawn on which terrain materials.
	/// </summary>
	[Property, Group( "Material Mappings" )]
	public List<TerrainMaterialMapping> Mappings { get; set; } = new();

	/// <summary>
	/// Use random clutter entry if no material mapping matches or no terrain is present.
	/// </summary>
	[Property, Group( "Fallback" )]
	public bool UseFallback { get; set; } = true;

	/// <summary>
	/// Cached terrain reference to avoid repeated GetComponent calls within same tile.
	/// </summary>
	[JsonIgnore, Hide]
	private Terrain _cachedTerrain;

	[JsonIgnore, Hide]
	private GameObject _cachedTerrainObject;

	protected override List<ClutterInstance> Generate( BBox bounds, ClutterDefinition clutter, Scene scene = null )
	{
		scene ??= Game.ActiveScene;
		if ( scene == null || clutter == null || clutter.IsEmpty )
			return [];

		// Clear terrain cache for new generation
		_cachedTerrain = null;
		_cachedTerrainObject = null;

		var pointCount = CalculatePointCount( bounds, Density );
		var points = JitteredGridPoints( bounds, pointCount );
		if ( Coverage < 1f )
			points = PointsInPatches( points );

		var instances = new List<ClutterInstance>( points.Length );

		if ( points.Length == 0 )
			return instances;

		var only = ParentTerrainOnly ? Parent?.GetComponentInParent<Terrain>() : null;
		if ( ParentTerrainOnly && Parent is not null && only is null )
			return instances;

		var sceneBounds = GetSceneBounds( scene );
		using var pooledTraces = RentGroundTraces( scene, points, sceneBounds );

		foreach ( var trace in pooledTraces.Span )
		{
			if ( !trace.Hit )
				continue;

			var terrain = GetTerrainFromTrace( trace );
			if ( only is not null && terrain != only )
				continue;

			if ( terrain == null )
			{
				if ( UseFallback )
				{
					var fallbackEntry = GetRandomEntry( clutter );
					if ( fallbackEntry != null )
					{
						instances.Add( CreateInstance( trace, fallbackEntry ) );
					}
				}
				continue;
			}

			// Query terrain material at hit position
			var materialInfo = terrain.GetMaterialAtWorldPosition( trace.HitPosition );
			if ( !materialInfo.HasValue || materialInfo.Value.IsHole )
				continue;

			var mapping = GetMapping( materialInfo.Value );
			if ( mapping is not null && mapping.Density < 1f && Random.Float( 0f, 1f ) >= mapping.Density )
				continue;

			var entry = GetEntry( clutter, mapping );
			if ( entry == null )
			{
				if ( UseFallback )
				{
					entry = GetRandomEntry( clutter );
				}
				if ( entry == null )
					continue;
			}

			instances.Add( CreateInstance( trace, entry ) );
		}

		// The scatterer lives on a resource: a terrain kept past this call holds its whole scene alive after it closes
		_cachedTerrain = null;
		_cachedTerrainObject = null;

		return instances;
	}

	/// <summary>
	/// The points that are in a patch, or between them, fewer towards its edge.
	/// </summary>
	private Vector3[] PointsInPatches( Vector3[] points )
	{
		var patches = CreatePatches( PatchSeed, PatchSize );
		var kept = new List<Vector3>( points.Length );

		foreach ( var point in points )
		{
			var density = PatchDensity( patches.Sample( point.x, point.y ), Coverage );
			if ( Random.Float( 0f, 1f ) < (BetweenPatches ? 1f - density : density) )
				kept.Add( point );
		}

		return kept.ToArray();
	}

	internal static INoiseField CreatePatches( int seed, float size ) =>
		Noise.SimplexField( new Noise.FractalParameters( seed, 1f / MathF.Max( size, 1f ), 3 ) );

	/// <summary>
	/// How dense clutter is where the patches' noise is <paramref name="noise"/>: 0 in a clearing, 1 inside a patch.
	/// </summary>
	internal static float PatchDensity( float noise, float coverage )
	{
		// The noise bunches up around a half. This spreads it evenly from 0 to 1, so that coverage is a share of the ground.
		var even = 1f / (1f + MathF.Exp( (0.5f - noise) * NoiseSpread ));
		return ((even - (1f - coverage)) / (coverage * PatchEdge)).Clamp( 0f, 1f );
	}

	private const float NoiseSpread = 14f;

	/// <summary>
	/// The share of a patch that's its thinning edge.
	/// </summary>
	private const float PatchEdge = 0.4f;

	private ClutterInstance CreateInstance( SceneTraceResult trace, ClutterEntry entry )
	{
		var scale = Random.Float( Scale.Min, Scale.Max );
		var normal = trace.Normal;
		var yaw = RandomYaw ? Random.Float( 0f, 360f ) : 0f;

		Rotation rotation;
		if ( AlignToNormal )
		{
			rotation = GetAlignedRotation( normal, yaw );
		}
		else
		{
			rotation = Rotation.FromYaw( yaw );
		}

		var position = trace.HitPosition + normal * HeightOffset;

		return new ClutterInstance
		{
			Transform = new Transform( position, rotation, scale ),
			Entry = entry
		};
	}

	/// <summary>
	/// Gets the Terrain component from a trace result, with caching.
	/// </summary>
	private Terrain GetTerrainFromTrace( SceneTraceResult trace )
	{
		var hitObject = trace.GameObject;
		if ( hitObject == null )
			return null;

		// Use cached terrain if hitting same object
		if ( _cachedTerrainObject == hitObject )
			return _cachedTerrain;

		// Cache the terrain lookup
		_cachedTerrainObject = hitObject;
		_cachedTerrain = hitObject.Components.Get<Terrain>();

		return _cachedTerrain;
	}

	/// <summary>
	/// The mapping of the material that shows most at the given position.
	/// </summary>
	private TerrainMaterialMapping GetMapping( Terrain.TerrainMaterialInfo materialInfo )
	{
		if ( Mappings is null or { Count: 0 } )
			return null;

		var dominantMaterial = materialInfo.GetDominantMaterial();
		if ( dominantMaterial is null )
			return null;

		foreach ( var mapping in Mappings )
		{
			if ( mapping.Material == dominantMaterial )
				return mapping;
		}

		return null;
	}

	/// <summary>
	/// Picks one of the mapping's entries by weight.
	/// </summary>
	private ClutterEntry GetEntry( ClutterDefinition clutter, TerrainMaterialMapping mapping )
	{
		if ( mapping is null || mapping.EntryIndices is null or { Count: 0 } )
			return null;

		var totalWeight = 0f;
		foreach ( var index in mapping.EntryIndices )
		{
			if ( index >= 0 && index < clutter.Entries.Count )
			{
				var entry = clutter.Entries[index];
				if ( entry?.HasAsset is true && entry.Weight > 0 )
					totalWeight += entry.Weight;
			}
		}

		if ( totalWeight <= 0 )
			return null;

		// Pick a weighted random entry
		var randomValue = Random.Float( 0f, totalWeight );
		var currentWeight = 0f;

		foreach ( var index in mapping.EntryIndices )
		{
			if ( index >= 0 && index < clutter.Entries.Count )
			{
				var entry = clutter.Entries[index];
				if ( entry?.HasAsset is true && entry.Weight > 0 )
				{
					currentWeight += entry.Weight;
					if ( randomValue <= currentWeight )
						return entry;
				}
			}
		}

		// Fallback: return last valid entry
		for ( var i = mapping.EntryIndices.Count - 1; i >= 0; i-- )
		{
			var index = mapping.EntryIndices[i];
			if ( index >= 0 && index < clutter.Entries.Count )
			{
				var entry = clutter.Entries[index];
				if ( entry?.HasAsset is true && entry.Weight > 0 )
					return entry;
			}
		}

		return null;
	}
}
