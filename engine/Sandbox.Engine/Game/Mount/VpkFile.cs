using Borealis.Source2;
using System.IO;
using Archive = Borealis.Source2.Resources.VpkFile;

namespace Sandbox.Mounting;

/// <summary>Skip whole folders before allocating entries in a VPK index.</summary>
public interface IVpkFilter
{
	bool IncludeFolder( string extension, string folder );
}

/// <summary>A read-only VPK directory and its companion files. Opening it only indexes the directory.</summary>
public sealed class VpkFile : IDisposable
{
	readonly Archive archive;
	internal ContentFiles Content { get; } = new();

	VpkFile( Archive archive )
	{
		this.archive = archive;
		Content.AddPackage( archive );
	}

	/// <summary>Open a VPK through the supplied filesystem. The optional filter receives extension and folder before indexing.</summary>
	public static VpkFile Open( BaseFileSystem files, string path, IVpkFilter filter = null )
	{
		ArgumentNullException.ThrowIfNull( files );
		ArgumentException.ThrowIfNullOrWhiteSpace( path );
		return new( Archive.Open( path, name => files.OpenRead( name ), filter is null ? null : filter.IncludeFolder ) );
	}

	/// <summary>Open a self-contained VPK stored in another file.</summary>
	public static VpkFile Open( byte[] bytes ) => new( Archive.Open( "embedded.vpk", _ => new MemoryStream( bytes, false ) ) );

	/// <summary>Indexed paths relative to the archive root.</summary>
	public IEnumerable<string> Files => archive.Files;

	/// <summary>Check for a file without reading its contents.</summary>
	public bool Contains( string path ) => archive.Contains( path );

	/// <summary>Read a file, or return null if missing.</summary>
	public byte[] Read( string path ) => archive.Read( path );

	/// <inheritdoc/>
	public void Dispose() => archive.Dispose();
}
