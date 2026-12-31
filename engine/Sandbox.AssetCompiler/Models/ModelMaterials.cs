using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.ModelMeshes;

namespace Sandbox.AssetCompiler.Models;

/// <summary>A document's material groups: which materials its meshes have, and which they can have instead.</summary>
static class ModelMaterials
{
	const string DefaultGroup = "default";

	/// <summary>Gives meshes the materials the document says, whatever their files do.</summary>
	public static void ApplyDefaults( ModelContents model )
	{
		var groups = model.Document.In( "MaterialGroupList", "DefaultMaterialGroup" ).ToArray();
		if ( groups.Length > 1 ) model.Error( "There can only be one default material group", groups[1] );
		foreach ( var mesh in model.Meshes.Values ) ApplyDefaults( model, mesh );
	}

	public static void ApplyDefaults( ModelContents model, ModelMesh mesh )
	{
		if ( model.Document.In( "MaterialGroupList", "DefaultMaterialGroup" ).FirstOrDefault() is not { } group ) return;
		var replacements = Replacements( group );
		var everything = group.Data.GetBool( "use_global_default" ) ? group.Data.GetString( "global_default_material" ) : null;
		MeshMerge.Rename( mesh.Mesh, x => everything ?? replacements.GetValueOrDefault( ModelFiles.FixedMaterial( x ), x ) );
	}

	/// <summary>What a group has instead of materials, by their names.</summary>
	static Dictionary<string, string> Replacements( ModelNode group )
	{
		var replacements = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var remap in group.Data.GetArray( "remaps" ) ) replacements.TryAdd( ModelFiles.FixedMaterial( remap.GetString( "from" ) ), remap.GetString( "to" ) );
		return replacements;
	}

	/// <summary>The groups games can choose from, the one the model has to begin with first. None if that's all there is.</summary>
	/// <param name="materials">What the model's drawn with.</param>
	public static List<(string Name, string[] Materials)> Groups( ModelContents model, IEnumerable<string> materials )
	{
		var groups = new List<(string, string[])>();
		var defaults = materials.Distinct( StringComparer.OrdinalIgnoreCase ).ToArray();
		foreach ( var node in model.Document.In( "MaterialGroupList", "MaterialGroup" ) )
		{
			if ( groups.Count == 0 ) groups.Add( (DefaultGroup, defaults) );
			if ( node.Name.Equals( DefaultGroup, StringComparison.OrdinalIgnoreCase ) )
			{
				model.Error( $"A material group can't be called \"{DefaultGroup}\"", node );
				continue;
			}
			var replacements = Replacements( node );
			groups.Add( (node.Name, [.. defaults.Select( x => replacements.GetValueOrDefault( x ) is { Length: > 0 } other ? ModelFiles.FixedMaterial( other ) : x )]) );
		}
		return groups;
	}
}
