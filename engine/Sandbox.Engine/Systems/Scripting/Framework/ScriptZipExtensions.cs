using System.ComponentModel;
using System.IO;
using System.IO.Compression;

namespace Sandbox.Internal;

// The catalog lists this for entry.Open() in scripts instead of the framework's, which hands out raw zlib streams
[EditorBrowsable( EditorBrowsableState.Never )]
public static class ScriptZipExtensions
{
	public static Stream Open( this ZipArchiveEntry entry ) => entry.SafeOpen();
}
