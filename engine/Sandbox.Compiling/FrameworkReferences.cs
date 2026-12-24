using Microsoft.CodeAnalysis;
using System.IO;
using System.Reflection;
using System.Reflection.PortableExecutable;

namespace Sandbox;

/// <summary>
/// Loads the framework assemblies from the bin/ref folder and makes 
/// them available globally to every compiler.
/// </summary>
[SkipHotload]
static class FrameworkReferences
{
	public static CaseInsensitiveDictionary<PortableExecutableReference> All { get; } = new();

	static FrameworkReferences()
	{
		var assembly = Assembly.GetExecutingAssembly();
		var resourceNames = assembly.GetManifestResourceNames()
									.Where( name => name.EndsWith( ".dll", StringComparison.OrdinalIgnoreCase ) )
									.ToArray();

		var referenceFiles = new List<string>();

		foreach ( var resourceName in resourceNames )
		{
			using ( var stream = assembly.GetManifestResourceStream( resourceName ) )
			{
				var meta = MetadataReference.CreateFromStream( stream, default, default, resourceName );
				All[resourceName] = meta;
			}
		}
	}

	static Assembly FindLoadedAssembly( string name )
	{
		var loadedAssembly = AppDomain.CurrentDomain.GetAssemblies()
			.FirstOrDefault( assembly => string.Compare( assembly.GetName().Name, name, StringComparison.OrdinalIgnoreCase ) == 0 );
		if ( loadedAssembly != null )
			return loadedAssembly;

		try
		{
			// .NET lazy loads assemblies so we might need to load it now...
			return Assembly.Load( name );
		}
		catch
		{
			return null;
		}
	}

	/// <summary>
	/// Find a framework reference by its assembly name
	/// </summary>
	public static PortableExecutableReference FindByName( string name )
	{
		if ( string.IsNullOrWhiteSpace( name ) )
			throw new ArgumentException( $"cannot be null or empty", nameof( name ) );

		//
		// Find a ref assembly
		//
		if ( All.TryGetValue( $"{name}.dll", out var frameworkReference ) )
		{
			return frameworkReference;
		}

		//
		// Find the assembly in our list of loaded assemblies
		// We should really only do this for things like Sandbox.* ?
		//
		var assembly = FindLoadedAssembly( name );

		if ( assembly == null )
		{
			throw new System.Exception( $"Couldn't find {name}.dll" );
		}

		if ( string.IsNullOrEmpty( assembly.Location ) )
		{
			throw new System.Exception( $"Found assembly {name}.dll ({assembly}) - but can't find PortableExecutableReference" );
		}

		return FromAssembly( assembly.Location, assembly.ManifestModule.ModuleVersionId );
	}

	internal static PortableExecutableReference FromAssembly( string path, Guid moduleId )
	{
		// The launcher can load bin/<platform>/managed ReadyToRun images. Their metadata
		// differs from the IL ProjectBuild used, so reference the matching IL for both.
		if ( new FileInfo( path ).Directory is { Name: "managed", Parent.Parent: { Name: "bin" } bin } )
		{
			var il = Path.Combine( bin.FullName, "managed", Path.GetFileName( path ) );
			if ( File.Exists( il ) )
			{
				var reference = FromFile( il );
				if ( reference.GetMetadata() is AssemblyMetadata metadata && metadata.GetModules()[0].GetModuleVersionId() == moduleId )
					return reference;
			}
		}

		return FromFile( path );
	}

	/// <summary>
	/// A reference read from a file, with the file's time and length when it was read.
	/// </summary>
	sealed record FileReference( DateTime WriteTimeUtc, long Length, PortableExecutableReference Reference );

	static readonly System.Collections.Concurrent.ConcurrentDictionary<string, FileReference> fileReferences = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// One reference per file, shared by every compiler, since every compile looks them up. Holds only the file's metadata,
	/// not its IL or ReadyToRun code. Read again when the file's time or length changes, after a rebuild.
	/// </summary>
	internal static PortableExecutableReference FromFile( string path )
	{
		var info = new FileInfo( path );
		var writeTime = info.LastWriteTimeUtc;
		var length = info.Length;

		if ( fileReferences.TryGetValue( path, out var cached ) && cached.WriteTimeUtc == writeTime && cached.Length == length )
			return cached.Reference;

		var reference = ReadMetadataOnly( path );
		fileReferences[path] = new FileReference( writeTime, length, reference );
		return reference;
	}

	/// <summary>
	/// A reference to a copy of the file's metadata block. Roslyn binds against metadata only, so the rest of the image is never read.
	/// </summary>
	static PortableExecutableReference ReadMetadataOnly( string path )
	{
		using var stream = File.OpenRead( path );
#pragma warning disable CA2000 // The reference keeps the metadata for as long as it's cached
		var module = ModuleMetadata.CreateFromStream( stream, PEStreamOptions.PrefetchMetadata | PEStreamOptions.LeaveOpen );
		return AssemblyMetadata.Create( module ).GetReference( filePath: path );
#pragma warning restore CA2000
	}

	private static List<string> LoadEmbeddedReferenceAssemblies()
	{
		var assembly = Assembly.GetExecutingAssembly();
		var resourceNames = assembly.GetManifestResourceNames()
			.Where( name => name.EndsWith( ".dll", StringComparison.OrdinalIgnoreCase ) )
			.ToArray();

		var tempDirectory = Path.Combine( Path.GetTempPath(), "EmbeddedRefs" );
		Directory.CreateDirectory( tempDirectory );

		var referenceFiles = new List<string>();

		foreach ( var resourceName in resourceNames )
		{
			var outputPath = Path.Combine( tempDirectory, resourceName );
			using ( var resourceStream = assembly.GetManifestResourceStream( resourceName ) )
			using ( var fileStream = new FileStream( outputPath, FileMode.Create, FileAccess.Write ) )
			{
				resourceStream.CopyTo( fileStream );
			}
			referenceFiles.Add( outputPath );
		}

		return referenceFiles;
	}
}
