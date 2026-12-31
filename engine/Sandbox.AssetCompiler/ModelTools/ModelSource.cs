using System.Runtime.InteropServices;
using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelTools;

/// <param name="Parent">The name of the bone it's on, or empty.</param>
/// <param name="Local">Relative to that bone.</param>
public readonly record struct ModelSourceBone( string Name, string Parent, Transform Local );

/// <summary>What the editor asks a model file, in the terms its documents use.</summary>
public static class ModelSource
{
	/// <summary>
	/// The names of its vertex data, as "texcoord$1", each once however many meshes have it. Those of vertices come before
	/// those of corners.
	/// </summary>
	public static List<string> StreamNames( SourceScene scene )
	{
		var names = new List<string>();
		var known = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var mesh in scene.Meshes )
		{
			Add( "position$0" );
			for ( var i = 0; i < SkinStreams( mesh ); i++ ) Add( $"boneIndicesAndWeights${i}" );
		}
		foreach ( var stream in scene.Meshes.SelectMany( x => x.Streams ) ) Add( $"{stream.Semantic}${stream.Index}" );
		return names;

		void Add( string name )
		{
			if ( known.Add( name ) ) names.Add( name );
		}

		// Each holds four bones
		static int SkinStreams( SourceMesh mesh )
		{
			if ( mesh.Skin is not { } skin ) return 0;
			var most = 0;
			for ( var i = 0; i + 1 < skin.Starts.Length; i++ ) most = Math.Max( most, skin.Starts[i + 1] - skin.Starts[i] );
			return (most + 3) / 4;
		}
	}

	/// <summary>Its bones, each before those on it.</summary>
	public static List<ModelSourceBone> Skeleton( SourceScene scene )
	{
		var bones = new List<ModelSourceBone>();
		for ( var i = 0; i < scene.Nodes.Count; i++ )
		{
			var node = scene.Nodes[i];
			if ( !node.IsJoint ) continue;

			var parent = node.Parent;
			while ( parent >= 0 && !scene.Nodes[parent].IsJoint ) parent = scene.Nodes[parent].Parent;
			var world = scene.WorldOf( i );
			bones.Add( new( node.Name, parent < 0 ? "" : scene.Nodes[parent].Name, parent < 0 ? world : scene.WorldOf( parent ).ToLocal( world ) ) );
		}
		return bones;
	}

	/// <summary>The triangles of its meshes, where they are in the file.</summary>
	/// <param name="mesh">The name of the one to give, either the file's or what ModelDoc shows. All of them if it's empty.</param>
	public static (Vector3[] Positions, uint[] Indices) Geometry( SourceScene scene, string mesh = "" )
	{
		var positions = new List<Vector3>();
		var indices = new List<uint>();
		var polygon = new List<Vector3>();
		var triangles = new List<int>();
		foreach ( var each in Named( scene, mesh ) )
		{
			var world = scene.WorldOf( each.Node );
			var first = positions.Count;
			foreach ( var position in each.Positions ) positions.Add( world.PointToWorld( position ) );
			for ( var (face, corner) = (0, 0); face < each.FaceSizes.Length; corner += each.FaceSizes[face++] )
			{
				polygon.Clear();
				triangles.Clear();
				for ( var i = 0; i < each.FaceSizes[face]; i++ ) polygon.Add( positions[first + each.Corners[corner + i]] );
				if ( !Triangulation.Add( CollectionsMarshal.AsSpan( polygon ), triangles ) ) continue;
				foreach ( var index in triangles ) indices.Add( (uint)(first + each.Corners[corner + index]) );
			}
		}
		return ([.. positions], [.. indices]);
	}

	static List<SourceMesh> Named( SourceScene scene, string name ) =>
		string.IsNullOrEmpty( name ) ? scene.Meshes : new ImportFilter( true, [name] ).Choose( scene );

	/// <summary>Its animations and how many frames each has. A file without any is a single frame of how it's posed.</summary>
	/// <param name="path">What the file is called, which that frame is named after.</param>
	public static List<(string Name, int FrameCount)> Takes( SourceScene scene, string path ) =>
		scene.Animations.Count > 0 ? scene.Animations.ConvertAll( x => (x.Name, x.FrameCount) ) : [(Path.GetFileNameWithoutExtension( path ), 1)];

	/// <summary>What its morph targets are moved by: its own controls, and one for each target that isn't moved by those.</summary>
	public static List<string> MorphChannels( SourceScene scene )
	{
		var names = scene.MorphControls.ConvertAll( x => x.Name );
		var known = names.ToHashSet( StringComparer.OrdinalIgnoreCase );
		known.UnionWith( scene.MorphRules.Select( x => x.Target ) );
		names.AddRange( scene.Meshes.SelectMany( x => x.Shapes ).Select( x => x.Name ).Where( known.Add ) );
		return names;
	}

	/// <summary>The materials that faces of these meshes have, each once.</summary>
	/// <param name="material">What a document calls each material.</param>
	public static List<string> MaterialsUsed( IEnumerable<SourceMesh> meshes, Func<SourceMaterial, string> material )
	{
		var names = new List<string>();
		var known = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var mesh in meshes )
		{
			foreach ( var slot in mesh.FaceMaterials.Distinct().Order() )
			{
				if ( (uint)slot < (uint)mesh.Materials.Count && material( mesh.Materials[slot] ) is { Length: > 0 } name && known.Add( name ) ) names.Add( name );
			}
		}
		return names;
	}

	/// <summary>All of its meshes as one, where they are in the file. Its polygons are as the file has them.</summary>
	/// <param name="material">What to call each material.</param>
	public static SourceMesh Polygons( SourceScene scene, Func<SourceMaterial, string> material ) => MeshMerge.Merge( scene, scene.Meshes, new(), material );
}
