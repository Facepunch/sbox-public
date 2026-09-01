namespace Sandbox.ModelDoc.Compile;

public readonly record struct ModelDocCompileArtifact
{
	public bool Success { get; init; }

	// Null when the compiler wrote to disk instead of memory.
	public byte[] CompiledData { get; init; }

	public static ModelDocCompileArtifact FromBytes( byte[] data ) =>
		new() { Success = data is { Length: > 0 }, CompiledData = data };
}
