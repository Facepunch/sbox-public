using Sandbox.AssetCompiler.Resources;

namespace Sandbox.AssetCompiler.Sources;

/// <summary>
/// What a model file (FBX, DMX, OBJ, VOX) holds, whichever format it came from: a hierarchy of nodes, the meshes on them,
/// and animation. Turned to the engine's axes (X forward, Y left, Z up), but otherwise as it was exported: lengths are in
/// the file's own units, which an import scale turns into inches, and nothing is split, welded or triangulated yet.
/// </summary>
public sealed class SourceScene
{
	/// <summary>
	/// Every node, each followed by everything under it, which is the order the compiled skeleton keeps. Cameras, lights and
	/// other things a model has no use for aren't here: what was under them is under their parent.
	/// </summary>
	public List<SourceNode> Nodes { get; } = [];

	public List<SourceMesh> Meshes { get; } = [];

	/// <summary>
	/// Every take in an FBX, or the first clip of a DMX. A file without any has none here, though used as an animation it's a single frame of
	/// how the file is posed.
	/// </summary>
	public List<SourceAnimation> Animations { get; } = [];

	/// <summary>Attachment points a DMX model has.</summary>
	public List<SourceAttachment> Attachments { get; } = [];

	/// <summary>What moves the morph targets of every mesh.</summary>
	public List<SourceMorphControl> MorphControls { get; } = [];

	/// <summary>How the controls move the targets. A target without one is moved by the control with its name.</summary>
	public List<SourceMorphRule> MorphRules { get; } = [];

	/// <summary>The scenes this file was exported from, when it says, by the paths it has them as.</summary>
	public List<string> ExportedFrom { get; } = [];

	/// <summary>What the artist should know about the file, though it could be read.</summary>
	public List<string> Warnings { get; } = [];

	public int FindNode( string name ) => Nodes.FindIndex( x => string.Equals( x.Name, name, StringComparison.OrdinalIgnoreCase ) );

	/// <summary>Where a node is in the scene's space, as the file is posed.</summary>
	public Transform WorldOf( int node )
	{
		var world = Transform.Zero;
		for ( ; node >= 0; node = Nodes[node].Parent ) world = Nodes[node].Local.ToWorld( world );
		return world;
	}
}

public sealed class SourceNode
{
	/// <summary>What the file calls it, but no two joints have the same.</summary>
	public string Name { get; set; }

	/// <summary>Index in <see cref="SourceScene.Nodes"/>, or -1.</summary>
	public int Parent { get; init; } = -1;

	/// <summary>
	/// Relative to its parent, as the file is posed: how it was bound when a mesh is skinned to it. Never scaled, since any
	/// scale the file has is already in the meshes and in where its children are.
	/// </summary>
	public Transform Local { get; set; } = Transform.Zero;

	/// <summary>It becomes a bone of the model: the file calls it one, or a mesh is skinned to it.</summary>
	public bool IsJoint { get; set; }

	/// <summary>The file itself calls it a bone, or animates it as one. Only these are in <see cref="SourceAnimation.World"/>.</summary>
	public bool IsBone { get; set; }

	/// <summary>Attributes the artist gave it.</summary>
	public Dictionary<string, string> Properties { get; } = new( StringComparer.OrdinalIgnoreCase );
}

/// <summary>Polygons with any number of sides, whose corners index each kind of vertex data separately.</summary>
public sealed class SourceMesh
{
	public string Name { get; init; }

	/// <summary>The node it's on, whose transform its vertices are relative to, or -1 when that's the scene.</summary>
	public int Node { get; init; } = -1;

	/// <summary>Every vertex the file has, used or not, so that indices into them mean the same everywhere.</summary>
	public Vector3[] Positions { get; set; } = [];

	/// <summary>Each corner's index into <see cref="Positions"/>, face by face, counter-clockwise from the front.</summary>
	public int[] Corners { get; set; } = [];

	/// <summary>How many corners each face has: at least 3.</summary>
	public int[] FaceSizes { get; set; } = [];

	/// <summary>Each face's index into <see cref="Materials"/>.</summary>
	public int[] FaceMaterials { get; set; } = [];

	/// <summary>The material slots, including ones no face uses.</summary>
	public List<SourceMaterial> Materials { get; } = [];

	/// <summary>Normals, texture coordinates, colours and anything else its corners have.</summary>
	public List<SourceStream> Streams { get; } = [];

	/// <summary>
	/// Null when nothing moves it. One that isn't skinned but is under a joint has a skin that moves all of it with that.
	/// </summary>
	public SourceSkin Skin { get; set; }

	public List<SourceShape> Shapes { get; } = [];

	public SourceStream FindStream( string semantic, int index = 0 ) =>
		Streams.Find( x => x.Index == index && string.Equals( x.Semantic, semantic, StringComparison.OrdinalIgnoreCase ) );
}

/// <summary>A material as a file refers to it, which is rarely the path of one.</summary>
public sealed class SourceMaterial
{
	internal const string Error = "materials/error.vmat";

	/// <summary>What the file calls it.</summary>
	public string Name { get; init; }

	/// <summary>The .vmat the artist gave it by path, or null.</summary>
	public string Path { get; init; }

	/// <summary>Its colour textures. Exporters keep these where the name was lost, so a .vmat beside one with its name is it.</summary>
	public List<string> Textures { get; } = [];

	/// <summary>The .vmat it is, going by what <paramref name="exists"/>, or its name when none does.</summary>
	public string Resolve( Func<string, bool> exists )
	{
		if ( !string.IsNullOrEmpty( Path ) ) return Path;

		foreach ( var candidate in Candidates() )
		{
			if ( exists( candidate ) ) return candidate;
		}
		return Name;
	}

	/// <summary>The .vmat a file means by a name in a format where that's what those are: an error material if it can't be one.</summary>
	internal static string PathOf( string name ) => string.IsNullOrWhiteSpace( name ) ? Error : Material( name ) ?? Material( $"{name}.vmat" ) ?? Error;

	IEnumerable<string> Candidates()
	{
		// Scenes that reference others have the other's name before a colon
		var colon = Name.LastIndexOf( ':' );
		if ( Material( colon + 1 < Name.Length ? Name[(colon + 1)..] : Name ) is { } named ) yield return named;

		foreach ( var texture in Textures )
		{
			// Textures have full paths on the artist's machine, so where the game's folder starts in one is anyone's guess
			var rest = texture.Replace( '\\', '/' );
			if ( rest.Contains( ':' ) || rest.StartsWith( '/' ) ) rest = rest[(rest.IndexOf( '/' ) + 1)..];
			while ( true )
			{
				if ( Material( System.IO.Path.ChangeExtension( rest, null ) ) is { } beside ) yield return beside;
				if ( rest.Contains( "_color." ) && Material( System.IO.Path.ChangeExtension( rest.Replace( "_color.", "." ), null ) ) is { } plain ) yield return plain;

				var slash = rest.IndexOf( '/' );
				if ( slash < 0 ) break;
				rest = rest[(slash + 1)..];
			}
		}
	}

	static string Material( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) ) return null;
		try
		{
			return ResourceNames.Fix( name, "vmat" );
		}
		catch ( ArgumentException )
		{
			return null;
		}
	}

	public override string ToString() => Path ?? Name;
}

/// <param name="Semantic">
/// "normal", "texcoord", "color", "tangent" (four components when it has the bitangent's sign), or the name of a stream of
/// the artist's own. Texture coordinates go down from the top, as the engine has them, and colours are from 0 to 1.
/// </param>
/// <param name="Index">Which one of them, from 0.</param>
/// <param name="Components">Floats in each value.</param>
public sealed record SourceStream( string Semantic, int Index, int Components )
{
	/// <summary>What the file calls it.</summary>
	public string Name { get; init; }

	public SourceStreamType Type { get; init; } = SourceStreamType.Float;

	public float[] Values { get; init; } = [];

	/// <summary>Each corner's value, as an index in values rather than floats.</summary>
	public int[] Corners { get; init; } = [];
}

/// <summary>What the values of a stream are kept as, which decides how a vertex stores them.</summary>
public enum SourceStreamType
{
	Float,
	/// <summary>Whole numbers.</summary>
	Integer,
	/// <summary>Four bytes from 0 to 1.</summary>
	Color,
}

/// <summary>
/// What moves each vertex. Meshes are bound to the skeleton as the file poses it: a file whose pose isn't the one it was
/// skinned in has its nodes put back in that.
/// </summary>
public sealed class SourceSkin
{
	/// <summary>The nodes that move it.</summary>
	public int[] Joints { get; init; } = [];

	/// <summary>Where each position's influences start in <see cref="Influences"/>, and one more for the end.</summary>
	public int[] Starts { get; init; } = [];

	/// <summary>Indices into <see cref="Joints"/> with weights that add up to 1, lightest first.</summary>
	public (int Joint, float Weight)[] Influences { get; init; } = [];

	/// <summary>Whether nothing moves a position.</summary>
	public bool IsLoose( int position ) => Starts[position] == Starts[position + 1];
}

/// <summary>A morph target, as what it changes, which can be nothing.</summary>
public sealed class SourceShape
{
	public string Name { get; init; }

	/// <summary>Indices into <see cref="SourceMesh.Positions"/> that it moves.</summary>
	public int[] Vertices { get; init; } = [];

	public Vector3[] Positions { get; init; } = [];

	/// <summary>Corners whose normals it changes, or none.</summary>
	public int[] NormalCorners { get; init; } = [];

	/// <summary>What it adds to each of those.</summary>
	public Vector3[] Normals { get; init; } = [];
}

/// <summary>A named place on a bone.</summary>
/// <param name="Joint">The name of the node it moves with.</param>
/// <param name="Local">Relative to that node.</param>
public sealed record SourceAttachment( string Name, string Joint, Transform Local );

/// <param name="Stereo">Has a left and a right half.</param>
public sealed record SourceMorphControl( string Name, bool Stereo = false, float Min = 0, float Max = 1 );

/// <param name="Target">The morph target it moves.</param>
/// <param name="Expression">How far, in terms of the controls.</param>
public sealed record SourceMorphRule( string Target, string Expression );

/// <summary>Animation sampled at a fixed rate.</summary>
public sealed class SourceAnimation
{
	/// <summary>What the file calls it (an FBX take). No two in a file have the same.</summary>
	public string Name { get; init; }

	public float FramesPerSecond { get; init; } = 30;

	/// <summary>At least 1. The last frame is at the end of the animation, so this is one more than its length.</summary>
	public int FrameCount { get; init; }

	/// <summary>It's made to be added to another animation.</summary>
	public bool IsDelta { get; init; }

	/// <summary>
	/// Each bone's transform at every frame, by its index in <see cref="SourceScene.Nodes"/>. These are in the scene's space
	/// rather than relative to a parent. Scale is how big it is there, the same on every axis, and doesn't affect its children.
	/// </summary>
	public Dictionary<int, Transform[]> World { get; } = [];

	/// <summary>How far each morph target is on at every frame, by name.</summary>
	public Dictionary<string, float[]> Morphs { get; } = new( StringComparer.OrdinalIgnoreCase );
}
