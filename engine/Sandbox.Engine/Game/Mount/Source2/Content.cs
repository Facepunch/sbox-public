using Borealis.Source2;
using Borealis.Source2.Resources;
using System.IO;

namespace Sandbox.Mounting.Source2;

// Loaders keep their own mount lifetime. Refreshing the game can never redirect a read to a new archive.
sealed class Content( Source2Mount mount, string scope = null, Content parent = null ) : IDisposable
{
	readonly BaseFileSystem files = mount.Files;
	volatile ContentFiles archives = new();
	BaseFileSystem loose;
	bool hasNativeAnimations, hasVnmAnimations;

	public ContentFiles Archives => archives;
	public bool IsDisposed => archives is null;

	public void Index( MountContext context, string path, string[] dependencies )
	{
		if ( files.DirectoryExists( path ) )
		{
			loose = files.CreateSubSystem( path );
			RegisterMaps( context, path );
			Register( context, loose.FindFile( "/", "*_c", recursive: true ) );
			return;
		}

		Register( context, AddArchive( path, includeFolder: IncludeFolder ) );
		RegisterMaps( context, Path.GetDirectoryName( path ) );
		foreach ( var dependency in dependencies )
			if ( files.FileExists( dependency ) ) Register( context, AddArchive( dependency, includeFolder: IncludeFolder ) );
	}

	void RegisterMaps( MountContext context, string root )
	{
		var folder = $"{root}/maps";
		if ( files.DirectoryExists( folder ) )
		{
			foreach ( var path in files.FindFile( folder, "*.vpk", recursive: false ) )
				RegisterMap( context, $"{folder}/{Path.GetFileName( path )}", false );
		}
	}

	void RegisterMap( MountContext context, string path, bool packed )
	{
		var name = Path.GetFileNameWithoutExtension( path );
		if ( name.EndsWith( "_dir", StringComparison.OrdinalIgnoreCase ) || !mount.IncludeMap( name ) ) return;

		// A numbered map is only a split VPK part if its directory archive exists alongside it.
		var separator = name.LastIndexOf( '_' );
		if ( separator >= 0 && name.Length - separator >= 4 && !name.AsSpan( separator + 1 ).ContainsAnyExceptInRange( '0', '9' ) )
		{
			var directory = path[..path.LastIndexOf( '_' )] + "_dir.vpk";
			if ( packed ? Contains( directory ) : files.FileExists( directory ) ) return;
		}

		context.Add( ResourceType.Scene, $"maps/{name}", new WorldScene( this, path, packed ) );
	}

	public bool Contains( string file, bool includeParents = false )
	{
		if ( archives?.Packages is not { } sources ) return false;
		if ( loose is not null ) return loose.FileExists( file );
		for ( int i = 0; i < sources.Count; i++ )
			if ( sources[i].Contains( file ) ) return true;
		return includeParents && parent?.Contains( file, includeParents: true ) == true;
	}

	public IEnumerable<string> AddArchive( string path, bool packed = false, Func<string, string, bool> includeFolder = null )
	{
		var nested = packed ? parent.Read( path ) ?? throw new FileNotFoundException( path ) : null;
		VpkFile archive = null;
		try
		{
			archive = VpkFile.Open( path, name => nested is null ? files.OpenRead( name ) : new MemoryStream( nested, false ), includeFolder );
			var paths = archive.Files;
			archives.AddPackage( archive );
			archive = null; // Content owns the archive until shutdown.
			return paths;
		}
		finally
		{
			archive?.Dispose();
		}
	}

	static bool IncludeFolder( string extension, string folder )
	{
		if ( extension == "vpk" ) return folder == "maps";
		// Keep private model and map dependencies available without registering them as standalone resources.
		if ( extension is "vmesh_c" or "vphys_c" or "vmorf_c" or "vagrp_c" or "vanim_c" or "vpost_c" ) return true;
		return ResourceKind( extension ) is not null && !folder.Equals( "panorama", StringComparison.OrdinalIgnoreCase )
			&& !folder.StartsWith( "panorama/", StringComparison.OrdinalIgnoreCase );
	}

	public static ResourceType? ResourceKind( ReadOnlySpan<char> extension ) => extension switch
	{
		"vtex_c" => ResourceType.Texture,
		"vmat_c" => ResourceType.Material,
		"vmdl_c" => ResourceType.Model,
		"vsnd_c" => ResourceType.Sound,
		"vnmclip_c" or "anim_c" => ResourceType.AnimationClip,
		"vnmskel_c" or "skel_c" => ResourceType.AnimationSkeleton,
		_ => null
	};

	void Register( MountContext context, IEnumerable<string> paths )
	{
		foreach ( var path in paths )
		{
			var extension = Path.GetExtension( path.AsSpan() );
			if ( extension is ".vpk" && loose is null && archives.Packages.Count == 1 ) RegisterMap( context, path, true );
			if ( extension.IsEmpty || ResourceKind( extension[1..] ) is not { } type ) continue;
			if ( loose is not null && path.StartsWith( "panorama/", StringComparison.OrdinalIgnoreCase ) ) continue;
			// VMix graphs have the same extension as sounds, but no audio stream.
			if ( type == ResourceType.Sound && path.StartsWith( "sounds/graphs/", StringComparison.OrdinalIgnoreCase ) ) continue;
			if ( Shadowed( path ) ) continue;

			var name = extension switch
			{
				".vnmclip_c" => Path.ChangeExtension( path, ".anim" ),
				".vnmskel_c" => Path.ChangeExtension( path, ".skel" ),
				_ => path[..^2]
			};

			// Only mixed formats can map different files to one .anim or .skel path.
			if ( type is ResourceType.AnimationClip or ResourceType.AnimationSkeleton )
			{
				if ( extension is ".vnmclip_c" or ".vnmskel_c" ) hasVnmAnimations = true;
				else hasNativeAnimations = true;
				if ( hasVnmAnimations && hasNativeAnimations && mount.FindResource( name ) is not null ) continue;
			}

			context.Add( type, name, CreateLoader( type, path ) );
		}
	}

	public ResourceLoader CreateLoader( ResourceType type, string path ) => type switch
	{
		ResourceType.Model => new ModelLoader( this, path ),
		ResourceType.Sound => new SoundLoader( this, path ),
		ResourceType.AnimationClip or ResourceType.AnimationSkeleton => new AnimationLoader( this, path ),
		_ => new SurfaceLoader( this, path )
	};

	public string FindDependency( string path, ResourceType type )
	{
		if ( string.IsNullOrEmpty( path ) ) return null;
		path = path.Replace( '\\', '/' ).TrimStart( '/' );
		// Resolving entity fields must not register every referenced file as a child.
		// The first actual load will ask the scene for its loader.
		if ( scope is not null )
			return Contains( path + "_c" ) ? $"{scope}/{path}" : parent.FindDependency( path, type );

		var entry = mount.FindResource( path );
		if ( entry is not null ) return entry.Type == type ? entry.Path : null;
		return loose is not null && type is ResourceType.Material or ResourceType.Texture ? path : null;
	}

	public string FindMaterial( string modelPath, string path )
	{
		if ( FindDependency( path, ResourceType.Material ) is { } original ) return original;
		foreach ( var fallback in mount.GetMaterialFallbacks( modelPath, path ) )
			if ( FindDependency( fallback, ResourceType.Material ) is { } material ) return material;

		return null;
	}

	bool Shadowed( string path )
	{
		var packages = archives.Packages;
		for ( int i = 0; i < packages.Count - 1; i++ )
			if ( packages[i].Contains( path ) ) return true;
		return false;
	}

	public Texture ReadTexture( string path )
	{
		if ( archives is not { } source ) return null;
		if ( loose is null ) return TextureStreamSource.Load( source, path );
		return Read( path ) is { } bytes ? Texture.FromVtex( bytes ) : null;
	}

	public byte[] ReadDependency( string path ) => Read( path + "_c" );

	public byte[] Read( string file )
	{
		var sources = archives?.Packages;
		if ( sources is null ) return null;
		if ( loose is not null )
		{
			if ( !loose.FileExists( file ) ) return null;
			using var stream = loose.OpenRead( file );
			var bytes = new byte[stream.Length];
			stream.ReadExactly( bytes );
			return bytes;
		}
		for ( int i = 0; i < sources.Count; i++ )
			if ( sources[i].Read( file ) is { } bytes ) return bytes;
		return parent?.Read( file );
	}

	public void Dispose()
	{
		var sources = archives?.Packages;
		archives = null;
		if ( sources is null ) return;
		foreach ( var archive in sources ) archive.Dispose();
	}
}
