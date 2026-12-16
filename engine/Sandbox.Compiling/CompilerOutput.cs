using Microsoft.CodeAnalysis;
using System.IO;
using System.Security.Cryptography;

namespace Sandbox;

public class CompilerOutput
{
	public CompilerOutput( Compiler compiler )
	{
		Compiler = compiler;
	}

	internal CompilerOutput( Compiler compiler, byte[] archiveBytes ) : this( compiler )
	{
		this.archiveBytes = archiveBytes;
		Archive = new CodeArchive( archiveBytes );
	}

	/// <summary>
	/// True if the build succeeded
	/// </summary>
	public bool Successful { get; internal set; }

	/// <summary>
	/// The compiler that has produced this build
	/// </summary>
	public Compiler Compiler { get; }

	/// <summary>
	/// The version of the assembly
	/// </summary>
	public Version Version { get; set; }

	/// <summary>
	/// The [assembly].dll contents for this build
	/// </summary>
	public byte[] AssemblyData { get; internal set; }

	/// <summary>
	/// A code archive created during the compile
	/// </summary>
	public CodeArchive Archive { get; internal set; }

	byte[] archiveBytes;
	internal byte[] GetArchiveBytes() => archiveBytes ??= Archive.Serialize();
	internal string CacheKey { get; set; }

	internal static byte[] ReadPrecompiledChecksum( string dll )
	{
		var hash = ReadPrecompiledFile( Path.ChangeExtension( dll, ".sha256" ), SHA256.HashSizeInBytes );
		return hash?.Length == SHA256.HashSizeInBytes ? hash : null;
	}

	internal static byte[] ReadPrecompiledFile( string path, int maxLength )
	{
		try
		{
			var file = new FileInfo( path );
			if ( !file.Exists || file.Length > maxLength || file.Attributes.HasFlag( FileAttributes.ReparsePoint ) )
				return null;

			return File.ReadAllBytes( path );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	internal void WritePrecompiled( string directory, bool includeArchive = false )
	{
		if ( Compiler.PrepareCacheKey && CacheKey is null )
			throw new InvalidOperationException( $"Missing build inputs for {Compiler.AssemblyName}." );

		var path = Path.Combine( directory, Compiler.AssemblyName );
		File.WriteAllBytes( path + ".dll", AssemblyData );
		if ( CacheKey is not null )
			File.WriteAllBytes( path + ".sha256", CodeArchiveCacheKey.Checksum( CacheKey, AssemblyData ) );
		if ( includeArchive )
			File.WriteAllBytes( path + ".cll", GetArchiveBytes() );
	}

	/// <summary>
	/// The [assembly].xml contents for this build
	/// </summary>
	public string XmlDocumentation { get; internal set; }

	/// <summary>
	/// A list of diagnostics caused by the previous build
	/// </summary>
	public List<Microsoft.CodeAnalysis.Diagnostic> Diagnostics { get; } = new();

	/// <summary>
	/// If an exception happened during the build, it'll be available here
	/// </summary>
	public Exception Exception { get; internal set; }

	/// <summary>
	/// For referencing this assembly from another compiler.
	/// </summary>
	internal PortableExecutableReference MetadataReference { get; set; }
}
