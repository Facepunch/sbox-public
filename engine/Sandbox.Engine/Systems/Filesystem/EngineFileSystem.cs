

using Sandbox.Engine;

namespace Sandbox;

internal static class EngineFileSystem
{
	public static LocalFileSystem Root { get; private set; }
	public static BaseFileSystem Config { get; private set; }
	public static BaseFileSystem Data { get; private set; }
	public static BaseFileSystem CoreContent { get; private set; }
	public static BaseFileSystem Mounted => GlobalContext.Current.FileMount;

	/// <summary>
	/// Content from libraries. This only exists in editor.
	/// </summary>
	public static BaseFileSystem LibraryContent { get; private set; }

	/// <summary>
	/// For tools, maintain a list of mounted addon content paths
	/// </summary>
	public static BaseFileSystem Assets { get; private set; }

	internal static BaseFileSystem DownloadedFiles { get; private set; }

	/// <summary>
	/// A place to write files temporarily. This is stored in memory so 
	/// cleaning up after yourself is a good idea (!)
	/// </summary>
	public static BaseFileSystem Temporary { get; private set; }

	/// <summary>
	/// The .source2/temp folder
	/// </summary>
	public static BaseFileSystem EditorTemporary { get; private set; }

	/// <summary>
	/// The folder holding the project's settings files
	/// </summary>
	internal static BaseFileSystem ProjectSettings { get; set; }

	/// <summary>
	/// Don't try to use the filesystem until you've called this!
	/// </summary>
	internal static void Initialize( string rootFolder, bool skipBaseFolderInit = false )
	{
		if ( Root != null )
			throw new System.Exception( "Filesystem Multi-Initialize" );

		Root = new LocalFileSystem( rootFolder );
		Temporary = new MemoryFileSystem();

		if ( skipBaseFolderInit ) return;

		if ( Application.IsEditor )
		{
			LibraryContent = new AggregateFileSystem();
			Root.CreateDirectory( "/.source2/temp" );
			EditorTemporary = Root.CreateSubSystem( "/.source2/temp" );
		}

		Assets = new AggregateFileSystem();
		CoreContent = new AggregateFileSystem();

		if ( Application.IsStandalone )
		{
			CoreContent.CreateAndMount( Root, "/core/" );

			Assets.CreateAndMount( Root, "/core/" );
		}
		else
		{
			CoreContent.CreateAndMount( Root, "/core/" );
			CoreContent.CreateAndMount( Root, "/addons/citizen/Assets/" );
			CoreContent.CreateAndMount( Root, "/addons/content/Assets/" );

			Assets.CreateAndMount( Root, "/core/" );
			Assets.CreateAndMount( Root, "/addons/citizen/Assets/" );
			Assets.CreateAndMount( Root, "/addons/content/Assets/" );
		}
	}

	/// <summary>
	/// Setup Config parameter
	/// </summary>
	internal static void InitializeConfigFolder( string name = "/config" )
	{
		Assert.NotNull( name );
		Assert.NotNull( Root );

		Root.CreateDirectory( "/config" );
		Config = Root.CreateSubSystem( "/config" );
	}

	/// <summary>
	/// Setup Download folder
	/// </summary>
	internal static void InitializeDownloadsFolder( string name = "/download" )
	{
		Assert.NotNull( name );
		Assert.NotNull( Root );

		// alex: Don't bother if we're in standalone mode, because games aren't able
		// to download anything from the backend
		if ( Application.IsStandalone )
			return;

		Root.CreateDirectory( $"{name}" );
		Root.CreateDirectory( $"{name}/.sv" );
		DownloadedFiles = Root.CreateSubSystem( $"{name}" );
	}

	/// <summary>
	/// Setup Addons parameter (there's no reason for this to exist now?)
	/// </summary>
	internal static void InitializeDataFolder( string name = "/data" )
	{
		Assert.NotNull( name );
		Assert.NotNull( Root );

		Root.CreateDirectory( $"{name}" );
		Data = Root.CreateSubSystem( $"{name}" );
	}

	/// <summary>
	/// Should only be called at the very death
	/// </summary>
	internal static void Shutdown()
	{
		BakeCache.Close();
		Config = null;

		DownloadedFiles?.Dispose();
		DownloadedFiles = null;

		// The root stays usable for whoever still holds a filesystem under it (Config, the content mounts), but
		// stops watching. On Linux every watch inside a tree shares one, and one left running on a folder that
		// is deleted and made again goes deaf, along with the watches that join it later.
		Root?.StopWatching();
		Root = null;
	}

	internal static void AddContentPath( string v )
	{
		CoreContent.Mount( new LocalFileSystem( v ) );
	}

	internal static void AddAssetPath( string ident, string path, bool tail = false, IReadOnlyList<string> nativePrefixes = null )
	{
		(Mounted ?? Assets).Mount( new LocalFileSystem( path ) );

		if ( nativePrefixes is not null )
		{
			var modName = $"mod_{ident}";
			NativeEngine.EngineGlue.AddSearchPath( path, modName, !tail );
			NativeEngine.EngineGlue.MarkPathIDByRequestOnly( modName, true );
			// Hammer's external map compile builds -searchpaths from PROJECT and mod_cloud.
			NativeEngine.EngineGlue.AddSearchPath( path, "PROJECT", !tail );

			foreach ( var prefix in nativePrefixes )
			{
				NativeEngine.EngineGlue.AddPrefixedSearchPath( path, "GAME", !tail, prefix );
				NativeEngine.EngineGlue.AddPrefixedSearchPath( path, "CONTENT", !tail, prefix );
			}
		}
		else if ( tail )
		{
			NativeEngine.FullFileSystem.AddCloudPath( $"mod_{ident}", path );
			NativeEngine.EngineGlue.AddSearchPath( path, "PROJECT", false );
		}
		else
		{
			NativeEngine.FullFileSystem.AddProjectPath( ident, path );
		}
	}
}
