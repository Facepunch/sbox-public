using System;

namespace Sandbox.ModelDoc.Document;

public sealed class ModelDocEditException : InvalidOperationException
{
	public string Path { get; }

	public ModelDocEditException( string path, string message ) : base( $"{path}: {message}" )
	{
		Path = path ?? throw new ArgumentNullException( nameof( path ) );
	}
}
