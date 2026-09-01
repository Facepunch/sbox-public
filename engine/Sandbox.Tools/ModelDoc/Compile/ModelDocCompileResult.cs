using System.Collections.Generic;
using Sandbox.ModelDoc.Document;

namespace Sandbox.ModelDoc.Compile;

public sealed class ModelDocCompileResult
{
	public bool Success { get; init; }

	// The exact source buffer handed to the compiler, or "" if it never compiled.
	public string SourceText { get; init; } = "";

	public byte[] CompiledData { get; init; }
	public IReadOnlyList<ModelDocDiagnostic> Diagnostics { get; init; } = [];
	public string Message { get; init; } = "";
}
