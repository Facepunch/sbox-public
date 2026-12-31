using System;
using Sandbox.AssetCompiler;

namespace Sandbox.ModelDoc.Compile;

public readonly record struct ModelDocCompileArtifact
{
	public bool Success { get; init; }

	// Null when the compiler wrote to disk instead of memory.
	public byte[] CompiledData { get; init; }

	public static ModelDocCompileArtifact FromBytes( byte[] data ) =>
		new() { Success = data is { Length: > 0 }, CompiledData = data };

	/// <summary>Everything the compile made, the model last, when it compiled to memory.</summary>
	internal IReadOnlyList<CompiledOutput> Outputs { get; init; }

	/// <summary>A compiled file it made for the model, by its path. Null if it didn't.</summary>
	internal byte[] Find( string path ) =>
		Outputs?.FirstOrDefault( x => string.Equals( x.Path, path.Replace( '\\', '/' ), StringComparison.OrdinalIgnoreCase ) )?.Data;

	internal static ModelDocCompileArtifact FromOutputs( IReadOnlyList<CompiledOutput> outputs ) =>
		new() { Success = outputs is not null, CompiledData = outputs?[^1].Data, Outputs = outputs };
}
