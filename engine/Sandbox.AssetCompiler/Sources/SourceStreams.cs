namespace Sandbox.AssetCompiler.Sources;

/// <summary>Names of vertex data, as model files and the model format have them.</summary>
static class SourceStreams
{
	/// <summary>"texcoord$1" is the second "texcoord", and a name without a number is the first.</summary>
	public static (string Semantic, int Index) Split( string name )
	{
		var dollar = name.LastIndexOf( '$' );
		return dollar > 0 && int.TryParse( name.AsSpan( dollar + 1 ), out var index ) && index >= 0 ? (name[..dollar], index) : (name, 0);
	}
}
