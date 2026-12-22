using Sandbox;
using System;
using System.IO;

namespace Editor.ShaderGraph;

/// <summary>Node and socket identify the graph location to focus when a diagnostic is activated.</summary>
public sealed record GraphDiagnostic( string Severity, string Message, string Node = null, string Socket = null, string Asset = null )
{
	// Keep long paths and backend details in the tooltip and the MCP message.
	internal string Summary { get; init; }

	internal static GraphDiagnostic From( Exception e )
	{
		if ( e is GraphCompileException error ) return error.Diagnostic;
		if ( e is not ShaderCompileException { Errors.Count: > 0 } shader ) return new( "Error", e.Message );

		// Borealis prefixes the first line with the generated filename. Keep the useful
		// error code and reason on the canvas, with all source excerpts available to copy.
		var first = shader.Errors[0].Split( '\n', 2 )[0].Trim();
		var prefix = Path.GetFileName( shader.Path ) + ": ";
		if ( first.StartsWith( prefix, StringComparison.OrdinalIgnoreCase ) ) first = first[prefix.Length..];
		return new( "Error", string.Join( "\n", shader.Errors ) ) { Summary = $"Borealis {first}" };
	}
}

internal sealed class GraphCompileException( GraphDiagnostic diagnostic ) : Exception( diagnostic.Message )
{
	public GraphDiagnostic Diagnostic { get; } = diagnostic;

	public static GraphCompileException At( string node, string socket, string message ) =>
		new( new( "Error", message, node, socket ) );
}
