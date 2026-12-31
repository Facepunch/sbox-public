namespace Sandbox.AssetCompiler.Sources;

static class SourcePath
{
	/// <summary>A path relative to a folder, with every ".." worked out.</summary>
	public static string Join( string folder, string relative )
	{
		var parts = new List<string>();
		foreach ( var part in $"{folder}/{relative}".Split( '/', '\\' ) )
		{
			if ( part is "" or "." ) continue;
			if ( part != ".." ) parts.Add( part );
			else if ( parts.Count > 0 ) parts.RemoveAt( parts.Count - 1 );
		}
		return string.Join( '/', parts );
	}
}
