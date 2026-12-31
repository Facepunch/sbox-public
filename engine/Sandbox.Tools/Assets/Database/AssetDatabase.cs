using NativeEngine;
using Sandbox.AssetCompiler;
using System;
using System.IO;
using System.IO.Enumeration;

namespace Editor;

/// <summary>
/// The assets in the mounted folders: which files each is made of, kept up to date as they change on disk. Main thread
/// only, but for what's asked of the dependencies.
/// </summary>
internal static partial class AssetDatabase
{
	static readonly Logger log = new( "AssetSystem" );

	static readonly ProfileScope UpdateFoldersScope = new( "AssetDatabase.UpdateFolders" );

	static readonly HashSet<string> ignoredFolders = new( StringComparer.OrdinalIgnoreCase )
	{
		"_buildcubemaps", ".git", ".vs", ".intermediate", "_bakeresourcecache", "_navgen", "obj"
	};

	/// <summary>
	/// Files in asset folders that are never assets. Compiles can still read them.
	/// </summary>
	static readonly string[] ignoredFiles =
	[
		"_bakeresourcecache.vpk", ".addon", ".editorconfig", ".gitattributes", ".gitignore", ".csproj", "launchsettings.json",
		".cs", ".json", ".scss", ".ini", ".ico", ".gif", ".ttf", ".html", ".tmp"
	];

	static List<AssetFolder> folders = [];
	static readonly Dictionary<string, FileAsset> assets = new( StringComparer.OrdinalIgnoreCase );
	static uint nextId;

	/// <summary>
	/// Goes up whenever a file that could be part of an asset changes.
	/// </summary>
	public static int ContentChanges { get; private set; } = 1;

	/// <summary>
	/// Whether to find out what assets are made from.
	/// </summary>
	public static bool LoadsDependencies { get; private set; }

	/// <summary>
	/// The folders, the one that hides the others first.
	/// </summary>
	public static IReadOnlyList<AssetFolder> Folders => folders;

	/// <summary>
	/// Registers the engine's asset types and finds what's in the folders mounted so far.
	/// </summary>
	public static void Initialize( bool loadDependencies, bool compileOnLoad )
	{
		LoadsDependencies = loadDependencies;
		CompilesOnLoad = compileOnLoad;

		AssetType.RegisterEngineTypes();
		UpdateFolders();
	}

	/// <summary>
	/// Looks through the folders that are mounted now, after they changed.
	/// </summary>
	public static void UpdateFolders()
	{
		ThreadSafe.AssertIsMainThread();
		using var timing = UpdateFoldersScope.Start();

		var mounted = MountedFolders();
		SetMounts( mounted );
		var removed = folders.Except( mounted ).ToHashSet();
		var added = mounted.Except( folders ).ToList();
		folders = mounted;

		scanning = true;
		try
		{
			foreach ( var folder in removed ) StopWatching( folder );
			if ( removed.Count > 0 ) RemoveFiles( x => removed.Contains( x.Folder ) );

			// Watched first, so nothing that changes during the scan is missed
			foreach ( var folder in added ) Watch( folder );
			AddFiles( added.AsParallel().AsOrdered().SelectMany( x => Scan( x ) ) );
		}
		finally
		{
			scanning = false;
		}

		ContentChanged();
		ReadDependencies();
		g_pResourceSystem.InvalidateDatabase();
		AssetSystem.AssetScanComplete();
	}

	static List<AssetFolder> MountedFolders()
	{
		var list = CUtlVectorString.Create( 8, 8 );
		try
		{
			FullFileSystem.GetModPaths( list );

			var found = new List<AssetFolder>();
			for ( var i = 0; i < list.Count(); i++ )
			{
				var mount = list.Element( i );
				var split = mount.IndexOf( '|' );
				var path = Path.GetFullPath( mount[(split + 1)..] ).Replace( '\\', '/' ).TrimEnd( '/' ) + "/";

				// The menu's folder is mounted again under its own name when it's the open project
				if ( Directory.Exists( path ) && !found.Exists( x => string.Equals( x.Path, path, StringComparison.OrdinalIgnoreCase ) ) )
					found.Add( new( mount[..split], path, found.Count ) );
			}
			return found;
		}
		finally
		{
			list.DeleteThis();
		}
	}

	// As a content build mounts them: what's generated and downloaded first, under everything else
	static void SetMounts( List<AssetFolder> folders )
	{
		ContentMount Mount( string mod ) => folders.Find( x => x.Mod == mod ) is { } folder ? new( folder.Mod, folder.Path, folder.IsReadOnly ) : null;

		ContentMount[] generated = [Mount( "transient" ), Mount( "cloud" )];
		var downloaded = EditorContentBuild.BuildClouds( Project.Current ).Select( x => new ContentMount( x.Mod, x.Path, IsReadOnly: true ) );
		var rest = folders.Where( x => x.Mod is not ("transient" or "cloud") ).Reverse().Select( x => new ContentMount( x.Mod, x.Path ) );
		AssetCompilers.Mounts = new ContentMounts( [.. generated.Where( x => x is not null ), .. downloaded, .. rest], Sandbox.CaseInsensitivePhysicalFileSystem.ResolveNativeCasing );
	}

	static List<(AssetType Type, AssetFile File)> Scan( AssetFolder folder, string subfolder = "" )
	{
		var root = folder.Path + subfolder;
		if ( !Directory.Exists( root ) ) return [];

		var files = new FileSystemEnumerable<(string Path, FileStamp Stamp)>( root,
			( ref FileSystemEntry entry ) => (entry.ToFullPath(), new( entry.LastWriteTimeUtc.UtcTicks, entry.Length )),
			new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true } )
		{
			ShouldIncludePredicate = ( ref FileSystemEntry entry ) => !entry.IsDirectory && AssetType.ForFile( entry.FileName, out _, out _ ) is not null && !IsIgnored( entry.FileName ),
			ShouldRecursePredicate = ( ref FileSystemEntry entry ) => !ignoredFolders.Contains( entry.FileName.ToString() ),
		};

		var found = new List<(AssetType, AssetFile)>();
		foreach ( var (path, stamp) in files )
		{
			var type = AssetType.ForFile( path, out var compiled, out var order );
			found.Add( (type, new( folder, Path.GetRelativePath( folder.Path, path ).Replace( '\\', '/' ), compiled, order, stamp )) );
		}
		return found;
	}

	static bool IsIgnored( ReadOnlySpan<char> name )
	{
		foreach ( var ignored in ignoredFiles )
		{
			if ( name.EndsWith( ignored, StringComparison.OrdinalIgnoreCase ) ) return true;
		}
		return false;
	}

	/// <summary>
	/// What an asset is known by: the path it has in any folder, with its type's own extension.
	/// </summary>
	static string KeyOf( AssetType type, string relativePath ) => Path.ChangeExtension( relativePath, type.FileExtension );

	/// <summary>
	/// The asset of a name compiled files use, or of a source's or compiled file's path in the folders. Null if there's none.
	/// </summary>
	public static FileAsset Find( string relativePath )
	{
		if ( string.IsNullOrEmpty( relativePath ) ) return null;
		if ( assets.TryGetValue( relativePath, out var asset ) ) return asset;
		return AssetType.ForFile( relativePath, out _, out _ ) is { } type ? assets.GetValueOrDefault( KeyOf( type, relativePath ) ) : null;
	}

	/// <summary>
	/// Adds a file, or brings up to date what's known of it. False if nothing about it changed.
	/// </summary>
	static bool AddFile( AssetType type, AssetFile file )
	{
		var key = KeyOf( type, file.RelativePath );
		var added = !assets.TryGetValue( key, out var asset );
		if ( added ) assets[key] = asset = new FileAsset( nextId++, type );
		if ( !asset.SetFile( file ) ) return false;

		if ( added ) AssetSystem.AssetAdded( asset );
		FilesChanged( asset );
		return true;
	}

	static bool AddFiles( IEnumerable<(AssetType Type, AssetFile File)> files )
	{
		var changed = false;
		foreach ( var (type, file) in files ) changed |= AddFile( type, file );
		return changed;
	}

	static bool RemoveFiles( Predicate<AssetFile> match )
	{
		var changed = false;
		foreach ( var asset in assets.Values.ToList() )
		{
			if ( !asset.RemoveFiles( match ) ) continue;
			FilesChanged( asset );
			changed = true;
		}
		return changed;
	}

	/// <summary>
	/// Looking through whole folders: assets are updated together afterwards, not each as its files are found.
	/// </summary>
	static bool scanning;

	static void FilesChanged( FileAsset asset )
	{
		DependenciesChanged( asset );
		if ( scanning ) AssetSystem.QueueUpdate( asset );
		else AssetSystem.AssetChanged( asset );
	}

	/// <summary>
	/// Registers a file that was just written, or gets the asset it's already part of. Null if it isn't an asset's.
	/// </summary>
	public static FileAsset Register( string fullPath )
	{
		ThreadSafe.AssertIsMainThread();

		var path = Path.GetFullPath( fullPath ).Replace( '\\', '/' );
		if ( FolderOf( path ) is not { } folder ) return null;

		FileChanged( folder, path[folder.Path.Length..] );
		return Find( path[folder.Path.Length..] );
	}

	static AssetFolder FolderOf( string fullPath ) => folders.Where( x => x.Contains( fullPath ) ).MaxBy( x => x.Path.Length );

	static void ContentChanged()
	{
		if ( !publishing ) ContentChanges++;
	}

	/// <summary>
	/// Finds the files of types registered since their folders were looked through.
	/// </summary>
	public static void TypesAdded( IReadOnlyCollection<AssetType> types )
	{
		if ( folders.Count == 0 || types.Count == 0 ) return;

		scanning = true;
		try
		{
			if ( AddFiles( folders.AsParallel().AsOrdered().SelectMany( x => Scan( x ) ).Where( x => types.Contains( x.Type ) ) ) ) ContentChanged();
		}
		finally
		{
			scanning = false;
		}

		// They have no path until they're updated, and what registers their files next needs it
		AssetSystem.Tick();
	}
}
