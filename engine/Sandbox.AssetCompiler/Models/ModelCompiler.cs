namespace Sandbox.AssetCompiler.Models;

/// <summary>
/// Compiles models (.vmdl) from ModelDoc documents. A compiled model has everything in it, each part in a block of its own:
/// meshes, animation and physics.
/// </summary>
sealed class ModelCompiler : TypeCompiler
{
	const int FormatVersion = 1;

	public override string Identifier => "CompileModel";

	public override string Extension => "vmdl";

	public override IReadOnlyList<(string Name, uint Version)> Versions { get; } = [("ModelDoc Compiler Version", 6)];

	public override void Compile( CompileContext context )
	{
		context.ResourceVersion = FormatVersion;
		context.BlocksFirst = true;
		new ModelBuild( context ).Compile();
	}
}
