using System;
using System.Collections.Generic;

namespace Sandbox.ModelDoc.Document;

public sealed class ModelDocDocumentException : InvalidOperationException
{
	public IReadOnlyList<ModelDocDiagnostic> Diagnostics { get; }

	public ModelDocDocumentException( string message, IReadOnlyList<ModelDocDiagnostic> diagnostics ) : base( message )
	{
		Diagnostics = diagnostics ?? throw new ArgumentNullException( nameof( diagnostics ) );
	}
}
