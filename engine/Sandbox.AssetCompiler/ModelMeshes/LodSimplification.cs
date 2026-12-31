namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>How a mesh is made simpler for a level of detail.</summary>
sealed record LodSimplification
{
	/// <summary>What happens to the faces of a material.</summary>
	/// <param name="Replacement">The material they get, which the mesh has to have already. Null to leave them out.</param>
	public sealed record MaterialCull( string Material, string Replacement );

	/// <summary>How many of its triangles to leave, from 0 to 1.</summary>
	public float Reduction { get; init; } = 0.5f;

	/// <summary>How far its surface can move, in parts of the mesh's size. There are more triangles left when it would be further.</summary>
	public float MaxError { get; init; } = float.MaxValue;

	/// <summary>Edges of the surface stay as they are, so that meshes that meet there still do.</summary>
	public bool LockBorders { get; init; } = true;

	/// <summary>Vertices can go across lines where normals or texture coordinates change suddenly.</summary>
	public bool CrossSeams { get; init; }

	/// <summary>But not across those where texture coordinates do.</summary>
	public bool KeepTexCoordSeams { get; init; } = true;

	/// <summary>How much to keep triangles even: 0 for not at all, 1 or 2.</summary>
	public int Regularity { get; init; } = 1;

	/// <summary>Leaves out parts that aren't connected to others once they're too small to matter.</summary>
	public bool PruneParts { get; init; }

	/// <summary>Leaves out vertex colours.</summary>
	public bool RemoveColors { get; init; }

	public IReadOnlyList<MaterialCull> MaterialCulls { get; init; } = [];

	/// <summary>Reads what an LODGroup says.</summary>
	public static LodSimplification Read( Kv3Value group, Action<string> warn )
	{
		var maxError = group.GetFloat( "auto_max_error" );
		return new()
		{
			Reduction = Math.Clamp( group.GetFloat( "auto_reduction", 0.5f ), 0.05f, 0.95f ),
			MaxError = maxError > 0 ? Math.Min( maxError, 1 ) : float.MaxValue,
			LockBorders = group.GetBool( "auto_lock_border_vertices", true ),
			CrossSeams = group.GetBool( "auto_permissive_simplification" ),
			KeepTexCoordSeams = group.GetBool( "auto_protect_uv_seams", true ),
			Regularity = group.GetInt( "auto_regularize", 1 ),
			PruneParts = group.GetBool( "auto_prune_isolated_components" ),
			RemoveColors = group.GetBool( "auto_strip_vertex_color" ),
			MaterialCulls = group.GetBool( "auto_material_culling_enabled" ) ? ReadCulls( group.GetArray( "material_culls" ), warn ) : [],
		};
	}

	static List<MaterialCull> ReadCulls( IReadOnlyList<Kv3Value> nodes, Action<string> warn )
	{
		var culls = new List<MaterialCull>();
		var names = nodes.Select( x => MaterialNames.Fix( x.GetString( "material" ) ) ).ToHashSet( StringComparer.OrdinalIgnoreCase );
		foreach ( var node in nodes )
		{
			var (material, replacement) = (node.GetString( "material" ), node.GetString( "replacement" ));
			if ( material.Length == 0 ) continue;
			if ( node.GetBool( "remove" ) ) culls.Add( new( material, null ) );
			else if ( replacement.Length == 0 ) warn( $"{material} is to be replaced, but not by what, so it stays" );
			else if ( names.Contains( MaterialNames.Fix( replacement ) ) ) warn( $"{material} is to be replaced by {replacement}, which is replaced or left out itself, so it stays" );
			else culls.Add( new( material, replacement ) );
		}
		return culls;
	}
}
