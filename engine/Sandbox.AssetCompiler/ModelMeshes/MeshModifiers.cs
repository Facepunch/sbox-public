using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>What the nodes under a mesh's own do to it.</summary>
static class MeshModifiers
{
	public static void Apply( ModelMesh mesh, string kind, Kv3Value node, Action<string> warn )
	{
		switch ( kind )
		{
			case "DiscardSkeleton":
				mesh.RemoveSkeleton();
				break;
			case "RemoveBoneAndChildren":
				foreach ( var name in node.GetArray( "bone_names" ) ) RemoveBoneAndChildren( mesh, name.AsString() );
				break;
			case "RemoveUnskinnedBones":
				RemoveUnskinnedBones( mesh );
				break;
			case "RenameBonePrefix":
				RenameBonePrefix( mesh, node.GetString( "prefix_to_match" ), node.GetString( "replacement" ), node.GetBool( "allow_nonmatching_bones" ) );
				break;
			case "OverrideVectorStream":
				OverrideStream( mesh.Mesh, node.GetString( "stream_name" ), node.GetVector3( "override_value" ), warn );
				break;
			case "RemoveStream":
				if ( Find( mesh.Mesh, node.GetString( "stream_name" ), warn ) is >= 0 and var removed ) mesh.Mesh.Streams.RemoveAt( removed );
				break;
			case "RenameStream":
				RenameStream( mesh.Mesh, node.GetString( "from_name" ), node.GetString( "to_name" ), warn );
				break;
			case "ConvertSkinBindToPivotPaint":
				PaintPivots( mesh );
				break;
			case "ComputeWrinkleMap":
				WrinkleMap.Compute( mesh, MathF.Abs( node.GetFloat( "neg_scale", -1 ) ), MathF.Abs( node.GetFloat( "pos_scale", 1 ) ) );
				break;
			default:
				throw new CompileException( $"A mesh can't be modified by a {kind}" );
		}
	}

	/// <summary>
	/// Takes out a bone with everything on it. What that moved goes with its parent, or for a root with another bone that
	/// isn't on it.
	/// </summary>
	static void RemoveBoneAndChildren( ModelMesh mesh, string name )
	{
		var bones = mesh.Bones;
		var bone = bones.FindIndex( x => x.Name.Equals( name, StringComparison.OrdinalIgnoreCase ) );
		if ( bone < 0 ) return;

		var goes = new bool[bones.Count];
		for ( var i = bone; i < goes.Length; i++ ) goes[i] = i == bone || (bones[i].Parent >= 0 && goes[bones[i].Parent]);
		var target = bones[bone].Parent >= 0 ? bones[bone].Parent : Array.IndexOf( goes, false );
		if ( target < 0 ) mesh.RemoveSkeleton();
		else mesh.RemoveBones( x => goes[x], target );
	}

	/// <summary>Takes out bones that move nothing, unless one that does is on them.</summary>
	static void RemoveUnskinnedBones( ModelMesh mesh )
	{
		var moves = new bool[mesh.Bones.Count];
		foreach ( var (joint, weight) in mesh.Mesh.Skin?.Influences ?? [] ) moves[mesh.Mesh.Skin.Joints[joint]] |= weight > 0;
		for ( var i = moves.Length - 1; i >= 0; i-- )
		{
			if ( moves[i] && mesh.Bones[i].Parent >= 0 ) moves[mesh.Bones[i].Parent] = true;
		}

		var target = Array.IndexOf( moves, true );
		if ( target < 0 ) mesh.RemoveSkeleton();
		else mesh.RemoveBones( x => !moves[x], target );
	}

	static void RenameBonePrefix( ModelMesh mesh, string prefix, string replacement, bool allowOthers )
	{
		if ( prefix.Length == 0 ) return;

		if ( !allowOthers && mesh.Bones.Find( x => !HasPrefix( x.Name ) ) is { } other ) throw new CompileException( $"The bone \"{other.Name}\" doesn't start with \"{prefix}\"" );
		mesh.RenameOwnBones( x => x is not null && HasPrefix( x ) ? replacement + x[prefix.Length..] : x );

		if ( mesh.Bones.Exists( x => x.Name.Length == 0 ) ) throw new CompileException( $"The bone \"{prefix}\" has no name left without its prefix" );
		var names = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		if ( mesh.Bones.Find( x => !names.Add( x.Name ) ) is { } twice ) throw new CompileException( $"Changing the prefix \"{prefix}\" to \"{replacement}\" makes two bones \"{twice.Name}\"" );

		bool HasPrefix( string name ) => name.StartsWith( prefix, StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>A stream by the name documents have for it, "color$1" for the second colours, or -1.</summary>
	static int Find( SourceMesh mesh, string name, Action<string> warn )
	{
		var (semantic, index) = Split( name );
		var found = mesh.Streams.FindIndex( x => x.Index == index && x.Semantic.Equals( semantic, StringComparison.OrdinalIgnoreCase ) );
		if ( found < 0 ) warn( $"The mesh has no \"{name}\", only {(mesh.Streams.Count > 0 ? string.Join( ", ", mesh.Streams.Select( x => $"{x.Semantic}${x.Index}" ) ) : "positions")}" );
		return found;
	}

	/// <summary>A $ without a number after it is as good as none.</summary>
	static (string Semantic, int Index) Split( string name ) => SourceStreams.Split( name.TrimEnd( '$' ) );

	static void RenameStream( SourceMesh mesh, string from, string to, Action<string> warn )
	{
		var stream = Find( mesh, from, warn );
		if ( stream < 0 || to.Length == 0 ) return;

		var (semantic, index) = Split( to );
		if ( mesh.FindStream( semantic, index ) is not null ) warn( $"\"{from}\" can't be called \"{to}\", since the mesh has that already" );
		else mesh.Streams[stream] = mesh.Streams[stream] with { Semantic = semantic, Index = index, Name = to };
	}

	static void OverrideStream( SourceMesh mesh, string name, Vector3 value, Action<string> warn )
	{
		var found = Find( mesh, name, warn );
		if ( found < 0 ) return;

		var stream = mesh.Streams[found];
		if ( stream.Type != SourceStreamType.Float || stream.Components > 4 ) throw new CompileException( $"\"{name}\" isn't made of vectors, so it can't be set to one" );
		var values = new float[] { value.x, value.y, value.z, 0 }[..stream.Components];
		mesh.Streams[found] = stream with { Values = values, Corners = new int[mesh.Corners.Length] };
	}

	/// <summary>
	/// Gives each vertex where the bone that moves it most is on its parent, for materials that move foliage themselves, and
	/// leaves the mesh without bones.
	/// </summary>
	static void PaintPivots( ModelMesh mesh )
	{
		const string name = "PivotPaint";
		var (polygons, skin, bones) = (mesh.Mesh, mesh.Mesh.Skin, mesh.Bones);
		var values = new float[Math.Max( 1, polygons.Positions.Length ) * 3];
		if ( skin is not null && bones.Count > 0 )
		{
			var pivots = bones.ConvertAll( x => x.Parent < 0 ? x.Bind.Position : bones[x.Parent].Bind.ToLocal( x.Bind ).Position );
			for ( var i = 0; i < polygons.Positions.Length; i++ )
			{
				// The heaviest comes last
				var pivot = pivots[skin.Starts[i] < skin.Starts[i + 1] ? skin.Joints[skin.Influences[skin.Starts[i + 1] - 1].Joint] : 0];
				(values[i * 3], values[i * 3 + 1], values[i * 3 + 2]) = (pivot.x, pivot.y, pivot.z);
			}
		}
		polygons.Streams.RemoveAll( x => x.Index == 0 && x.Semantic.Equals( name, StringComparison.OrdinalIgnoreCase ) );
		polygons.Streams.Add( new( name, 0, 3 ) { Name = name, Values = values, Corners = polygons.Corners } );
		mesh.RemoveSkeleton();
	}
}
