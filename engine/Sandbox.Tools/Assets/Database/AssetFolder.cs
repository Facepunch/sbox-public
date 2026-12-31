using System;

namespace Editor;

/// <summary>
/// A mounted folder of assets.
/// </summary>
/// <param name="Mod">What compiled files call it.</param>
/// <param name="Path">Absolute, with forward slashes and one at the end.</param>
/// <param name="Order">0 hides files of the same path in every other folder.</param>
internal sealed record AssetFolder( string Mod, string Path, int Order )
{
	/// <summary>
	/// What's here is used as it is: downloaded packages.
	/// </summary>
	public bool IsReadOnly => Mod == "cloud";

	public bool Contains( string fullPath ) => fullPath.StartsWith( Path, StringComparison.OrdinalIgnoreCase );
}

/// <summary>
/// One of the files that make an asset: a source, or its compiled file.
/// </summary>
/// <param name="Folder">The folder it's in.</param>
/// <param name="RelativePath">Its path in that folder, cased as on disk.</param>
/// <param name="IsCompiled">Its compiled file, rather than a source.</param>
/// <param name="ExtensionOrder">Its extension's place in its type's list of them: the first there is is the source.</param>
/// <param name="Stamp">What it was when it was last looked at.</param>
internal sealed record AssetFile( AssetFolder Folder, string RelativePath, bool IsCompiled, int ExtensionOrder, FileStamp Stamp )
{
	public string FullPath => Folder.Path + RelativePath;
}

/// <summary>
/// Tells a file that changed from one that's only been reported again.
/// </summary>
internal readonly record struct FileStamp( long Written, long Size )
{
	/// <summary>
	/// A file's stamp now, or null if it isn't there.
	/// </summary>
	public static FileStamp? Of( string path )
	{
		var info = new System.IO.FileInfo( path );
		return info.Exists ? new( info.LastWriteTimeUtc.Ticks, info.Length ) : null;
	}
}
