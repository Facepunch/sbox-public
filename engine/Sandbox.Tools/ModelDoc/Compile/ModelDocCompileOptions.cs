namespace Sandbox.ModelDoc.Compile;

// Tests swap in a stand-in to skip native interop.
public delegate ModelDocCompileArtifact ModelDocCompileFunction( string sourcePath, string sourceText );

public sealed class ModelDocCompileOptions
{
	public bool ForceRebuild { get; init; }

	// Null routes through the resource compiler.
	public ModelDocCompileFunction CompileFunction { get; init; }
}
