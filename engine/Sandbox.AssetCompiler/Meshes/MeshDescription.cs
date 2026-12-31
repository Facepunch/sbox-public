using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Meshes;

/// <summary>A render mesh of a model as its source describes it, for <see cref="MeshCompiler"/>.</summary>
sealed class MeshDescription
{
	/// <summary>What the model calls it, for messages.</summary>
	public string Name { get; init; } = "";

	/// <summary>
	/// The polygons after everything that changes them, in the model's space and in inches: what a node's files hold is made
	/// one with <see cref="MeshMerge"/>. Its materials' names are what they resolved to.
	/// </summary>
	public SourceMesh Mesh { get; init; }

	/// <summary>The names of the bones that joints of the mesh's skin are indices of.</summary>
	public IReadOnlyList<string> Joints { get; init; } = [];

	/// <summary>All of it is relative to this bone and moves with it, whatever its skin says, unless null.</summary>
	public string ParentBone { get; init; }

	/// <summary>The model's skeleton, parents before their children. The mesh keeps only those it needs.</summary>
	public IReadOnlyList<MeshBone> Bones { get; init; } = [];

	/// <summary>Bones to keep though nothing is skinned to them.</summary>
	public IReadOnlySet<string> KeepBones { get; init; } = new HashSet<string>();

	public IReadOnlyList<MeshAttachment> Attachments { get; init; } = [];

	public IReadOnlyList<MeshHitboxSet> HitboxSets { get; init; } = [];

	/// <summary>Triangles sorted for materials that blend, by the material's name in the mesh.</summary>
	public IReadOnlyDictionary<string, InsideOutSort> InsideOut { get; init; } = new Dictionary<string, InsideOutSort>();

	/// <summary>Stores normals and tangents as floats, for surfaces smooth enough to show that they're packed.</summary>
	public bool FullTangents { get; init; }

	/// <summary>Stores texture coordinates, and everything else, as floats.</summary>
	public bool HighPrecisionTexCoords { get; init; }

	/// <summary>Adds how curved the surface is at each vertex, which skin shaders use.</summary>
	public bool Curvature { get; init; }

	/// <summary>Streams textures as the parts of the mesh with the most detail need them, rather than as nearly all of it does.</summary>
	public bool PreferDenseTexCoords { get; init; }

	/// <summary>The folder materials are in when they aren't where their names say.</summary>
	public string MaterialFolder { get; init; }

	/// <summary>Leaves the triangles in the order they came.</summary>
	public bool KeepOrder { get; init; }

	/// <summary>
	/// What games set to move the shapes of any of the model's meshes. The shapes are left out when there are no controls or
	/// rules.
	/// </summary>
	public IReadOnlyList<SourceMorphControl> MorphControls { get; init; } = [];

	/// <summary>How the controls move each shape of the model. One without a rule never moves.</summary>
	public IReadOnlyList<SourceMorphRule> MorphRules { get; init; } = [];

	/// <summary>
	/// By the name of a shape, how much it stretches or squeezes the surface at some of the mesh's positions, for materials
	/// with wrinkles.
	/// </summary>
	public IReadOnlyDictionary<string, (int[] Vertices, float[] Values)> Wrinkles { get; init; } = new Dictionary<string, (int[], float[])>();

	public MorphOptions Morphs { get; init; } = new();
}

/// <summary>How to store the morph targets of a mesh.</summary>
sealed record MorphOptions
{
	/// <summary>Stores the mesh's "speed" stream with where they move it.</summary>
	public bool IncludeSpeed { get; init; } = true;

	public bool IncludeWrinkle { get; init; } = true;

	/// <summary>Each is stored as rectangles around the vertices it moves, no more of them than makes pieces shorter than this.</summary>
	public int CutMin { get; init; } = 32;

	/// <summary>How long the sides of those rectangles can be.</summary>
	public int CutMax { get; init; } = 512;
}

/// <param name="Parent">Index of its parent, or -1.</param>
/// <param name="Bind">Where it is in the model's space when meshes are bound to it.</param>
sealed record MeshBone( string Name, int Parent, Transform Bind );

/// <summary>A place on a model that moves with up to three bones.</summary>
sealed record MeshAttachment( string Name, IReadOnlyList<MeshAttachmentInfluence> Influences )
{
	/// <summary>Only its position follows the bones.</summary>
	public bool IgnoreRotation { get; init; }
}

/// <param name="Bone">The bone it moves with.</param>
/// <param name="Local">Relative to that.</param>
/// <param name="IsRoot">Relative to the model's own transform rather than a bone.</param>
sealed record MeshAttachmentInfluence( string Bone, Transform Local, float Weight = 1, bool IsRoot = false );

sealed record MeshHitboxSet( string Name, IReadOnlyList<MeshHitbox> Hitboxes );

enum MeshHitboxShape
{
	Box,
	Sphere,
	Capsule,
	Cylinder,
}

/// <summary>Something traces can hit, that moves with a bone.</summary>
sealed record MeshHitbox( string Name, string Bone, MeshHitboxShape Shape )
{
	/// <summary>A box's corner, or one end of a capsule, relative to the bone.</summary>
	public Vector3 Min { get; init; }

	public Vector3 Max { get; init; }
	public float Radius { get; init; }
	public string Surface { get; init; } = "";
	public bool TranslationOnly { get; init; }
	public IReadOnlyList<string> Tags { get; init; } = [];
	public Color32 Color { get; init; } = Color32.White;
}

/// <summary>How to order the triangles of one that blends without sorting while it's drawn: those further in first.</summary>
/// <param name="TwoSided">Adds the back of every triangle, for materials that draw only fronts.</param>
sealed record InsideOutSort( bool TwoSided );
