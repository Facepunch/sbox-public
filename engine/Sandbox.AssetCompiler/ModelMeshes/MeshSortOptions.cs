using Sandbox.AssetCompiler.Meshes;

namespace Sandbox.AssetCompiler.ModelMeshes;

/// <summary>Reads the MeshSortOptions of a mesh.</summary>
static class MeshSortOptions
{
	/// <summary>The materials whose triangles are sorted, for <see cref="MeshDescription.InsideOut"/>.</summary>
	/// <param name="node">The node, or null when the mesh has none.</param>
	public static Dictionary<string, InsideOutSort> Read( Kv3Value node )
	{
		var sorted = new Dictionary<string, InsideOutSort>( StringComparer.OrdinalIgnoreCase );
		foreach ( var options in node.GetArray( "per_material_options" ) )
		{
			if ( options.GetBool( "inside_out_sort" ) ) sorted.TryAdd( MaterialNames.Fix( options.GetString( "material_name" ) ), new( options.GetBool( "make_two_sided" ) ) );
		}
		return sorted;
	}
}
