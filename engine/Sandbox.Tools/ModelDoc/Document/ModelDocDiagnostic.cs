using System;

namespace Sandbox.ModelDoc.Document;

public enum ModelDocDiagnosticSeverity
{
	Info,
	Warning,
	Error
}

/// <summary>A non-destructive load, upgrade, or schema-validation finding.</summary>
public sealed class ModelDocDiagnostic
{
	public ModelDocDiagnosticSeverity Severity { get; }
	public string Code { get; }
	public string Path { get; }
	public string Message { get; }

	public ModelDocDiagnostic( ModelDocDiagnosticSeverity severity, string code, string path, string message )
	{
		Severity = severity;
		Code = RequireText( code, nameof( code ) );
		Path = RequireText( path, nameof( path ) );
		Message = RequireText( message, nameof( message ) );
	}

	public override string ToString() => $"{Severity} {Code} at {Path}: {Message}";

	private static string RequireText( string value, string paramName )
	{
		ArgumentNullException.ThrowIfNull( value );

		if ( value.Length == 0 )
			throw new ArgumentException( "Value cannot be empty.", paramName );

		return value;
	}
}
