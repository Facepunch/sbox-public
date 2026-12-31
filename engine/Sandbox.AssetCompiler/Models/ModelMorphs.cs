using Sandbox.AssetCompiler.Meshes;
using Sandbox.AssetCompiler.Sources;

namespace Sandbox.AssetCompiler.Models;

/// <summary>Reads what moves a model's morph targets, which is the same for all its meshes.</summary>
static class ModelMorphs
{
	public static List<SourceMorphControl> Controls( ModelContents model ) => [.. model.Document.In( "MorphControlList", "MorphControl" )
		.Select( x => new SourceMorphControl( x.Name, x.Data.GetBool( "stereo" ), x.Data.GetFloat( "min_value" ), x.Data.GetFloat( "max_value" ) ) )];

	public static List<SourceMorphRule> Rules( ModelContents model ) => [.. model.Document.In( "MorphRuleList", "MorphRule" )
		.Select( x => new SourceMorphRule( x.Data.GetString( "target" ), x.Data.GetString( "expression" ) ) )];

	/// <summary>How to store those of a mesh.</summary>
	public static MorphOptions Options( ModelNode mesh )
	{
		var node = mesh.Below.FirstOrDefault( x => x.Is( "MorphParams" ) )?.Data;
		return new()
		{
			IncludeSpeed = node.GetBool( "include_speed", true ),
			IncludeWrinkle = node.GetBool( "include_wrinkle", true ),
			CutMin = node.GetInt( "cut_min", 32 ),
			CutMax = node.GetInt( "cut_max", 512 ),
		};
	}

	/// <summary>What games call the controls. One for both sides of a face is two.</summary>
	public static List<string> Names( ModelContents model ) => [.. Controls( model ).SelectMany( x => x.Stereo ? (string[])[$"right_{x.Name}", $"left_{x.Name}"] : [x.Name] )];
}
