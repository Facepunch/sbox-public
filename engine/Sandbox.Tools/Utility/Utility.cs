using Facepunch.ActionGraphs;
using NativeEngine;
using Sandbox.Engine.Settings;
using Sandbox.Engine.Shaders;
using Sandbox.Internal;
using Sandbox.Utility;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace Editor;

public static partial class EditorUtility
{
	public class OnInspectArgs : EventArgs
	{
		public bool Cancel { get; set; }

		public object Object { get; set; }
	}

	/// <summary>
	/// Called when InspectorObject changes
	/// </summary>
	public static event Action<OnInspectArgs> OnInspect;

	static object _inspectorObject;

	/// <summary>
	/// Set the object to be inspected by the inspector.
	/// </summary>
	public static object InspectorObject
	{
		get => _inspectorObject;
		set
		{
			if ( _inspectorObject == value ) return;

			if ( OnInspect == null )
			{
				_inspectorObject = value;
				return;
			}

			var eventArgs = new OnInspectArgs
			{
				Object = value,
				Cancel = false
			};

			OnInspect.Invoke( eventArgs );

			if ( eventArgs.Cancel == false )
			{
				_inspectorObject = eventArgs.Object;
			}
		}
	}

	public static void AddLogger( Action<LogEvent> logger )
	{
		Sandbox.Diagnostics.Logging.OnMessage += logger;
	}

	public static void RemoveLogger( Action<LogEvent> logger )
	{
		Sandbox.Diagnostics.Logging.OnMessage -= logger;
	}

	public static ConCmdAttribute.AutoCompleteResult[] AutoComplete( string text, int maxCount )
	{
		return ConVarSystem.GetAutoComplete( text, maxCount );
	}

	/// <summary>
	/// Get all the root panels.
	/// </summary>
	public static HashSet<IPanel> GetRootPanels() => IPanel.GetAllRootPanels();

	public static void SendToRecycleBin( string filename )
	{
		NativeEngine.EngineGlobal.Plat_SafeRemoveFile( filename );
	}

	/// <summary>
	/// Opens a folder or URL. For a file, opens its containing folder and selects the file on Windows.
	/// </summary>
	public static void OpenFolder( string path )
	{
		if ( File.Exists( path ) )
		{
			path = Path.GetFullPath( path );

			if ( OperatingSystem.IsWindows() )
			{
				var explorer = Path.Combine( Environment.GetFolderPath( Environment.SpecialFolder.Windows ), "explorer.exe" );
				Process.Start( explorer, $"/select,\"{path}\"" );
				return;
			}

			path = Path.GetDirectoryName( path );
		}
		else if ( Path.IsPathFullyQualified( path ) && !Directory.Exists( path ) )
		{
			// An asset in the compile history may have been deleted or renamed.
			path = Path.GetDirectoryName( path ) ?? path;
		}

		Process.Start( new ProcessStartInfo
		{
			FileName = path,
			UseShellExecute = true,
			Verb = "open",
		} );
	}

	/// <summary>
	/// Opens a file or URL with its associated application. Windows can prompt for an application.
	/// </summary>
	public static void OpenFile( string path )
	{
		if ( string.IsNullOrWhiteSpace( path ) )
			return;

		var startInfo = new ProcessStartInfo
		{
			FileName = path,
			UseShellExecute = true,
			Verb = "open",
		};

		try
		{
			try
			{
				Process.Start( startInfo );
			}
			catch ( Win32Exception e ) when ( OperatingSystem.IsWindows() && e.NativeErrorCode == 1155 && File.Exists( path ) ) // ERROR_NO_ASSOCIATION
			{
				startInfo.Verb = "openas";
				Process.Start( startInfo );
			}
		}
		catch ( Win32Exception e )
		{
			// The path and exception message can contain an account-link URL.
			Log.Warning( $"Could not open file or URL: {System.Runtime.InteropServices.Marshal.GetPInvokeErrorMessage( e.NativeErrorCode )}" );
		}
	}

	private static string GetDestinationPath( string source, string directory )
	{
		var fileName = System.IO.Path.GetFileName( source );
		var destinationPath = System.IO.Path.Combine( directory, fileName );

		return destinationPath;
	}

	/// <summary>
	/// Moves an asset's source and compiled files to a directory (if they exist)
	/// </summary>
	public static void MoveAssetToDirectory( Asset asset, string directory, bool overwrite = true )
	{
		var currentPath = System.IO.Path.GetDirectoryName( asset.AbsolutePath );

		// fuck me c# - is this how we compare paths
		var dirA = System.IO.Path.GetFullPath( currentPath ).ToLower().Trim( '/', '\\' );
		var dirB = System.IO.Path.GetFullPath( directory ).ToLower().Trim( '/', '\\' );

		// already in this directory!
		if ( dirA == dirB )
			return;

		string filename = Path.GetFileName( asset.AbsolutePath );
		MoveAsset( asset, Path.Combine( dirB, filename ) );
	}

	public static void RenameDirectory( string directory, string newDirectory, bool recursive = false )
	{
		if ( !System.IO.Directory.Exists( directory ) )
			return;

		// don't allow moving a folder inside a subfolder of itself!
		if ( IsSameOrDescendantDirectory( directory, newDirectory ) )
			return;

		if ( !System.IO.Directory.Exists( newDirectory ) )
			System.IO.Directory.CreateDirectory( newDirectory );


		var assets = AssetSystem.All
			.Where( x => IsDirectChildPath( directory, x.AbsolutePath ) )
			.ToArray();
		foreach ( var asset in assets )
		{
			if ( !System.IO.Path.Exists( asset.AbsolutePath ) ) continue;
			MoveAssetToDirectory( asset, newDirectory );
		}

		var files = System.IO.Directory.GetFiles( directory, "*", System.IO.SearchOption.TopDirectoryOnly );
		foreach ( var file in files )
		{
			var newFile = System.IO.Path.Combine( newDirectory, System.IO.Path.GetFileName( file ) );
			System.IO.File.Move( file, newFile );
		}

		var folders = System.IO.Directory.GetDirectories( directory, "*", System.IO.SearchOption.TopDirectoryOnly );
		foreach ( var folder in folders )
		{
			var newFolder = System.IO.Path.Combine( newDirectory, System.IO.Path.GetFileName( folder ) );
			RenameDirectory( folder, newFolder, true );
		}

		if ( !recursive ) System.IO.Directory.Delete( directory, true );
	}

	internal static bool IsSameOrDescendantDirectory( string directory, string candidate )
	{
		var directoryPath = NormalizeDirectoryPath( directory );
		var candidatePath = NormalizeDirectoryPath( candidate );
		var directoryPrefix = directoryPath.EndsWith( '/' ) ? directoryPath : $"{directoryPath}/";

		return string.Equals( candidatePath, directoryPath, StringComparison.OrdinalIgnoreCase )
			|| candidatePath.StartsWith( directoryPrefix, StringComparison.OrdinalIgnoreCase );
	}

	internal static bool IsDirectChildPath( string directory, string candidate )
	{
		if ( string.IsNullOrWhiteSpace( candidate ) )
			return false;

		candidate = candidate.Replace( '\\', '/' );
		if ( !System.IO.Path.IsPathFullyQualified( candidate ) )
			return false;

		var directoryPath = NormalizeDirectoryPath( directory );
		var candidatePath = NormalizePath( candidate );
		var directoryPrefix = directoryPath.EndsWith( '/' ) ? directoryPath : $"{directoryPath}/";

		return candidatePath.StartsWith( directoryPrefix, StringComparison.OrdinalIgnoreCase )
			&& candidatePath.IndexOf( '/', directoryPrefix.Length ) == -1;
	}

	private static string NormalizeDirectoryPath( string path )
	{
		return System.IO.Path.TrimEndingDirectorySeparator( NormalizePath( path ) );
	}

	private static string NormalizePath( string path )
	{
		return System.IO.Path.GetFullPath( path.Replace( '\\', '/' ) ).NormalizeFilename( false );
	}

	/// <summary>
	/// Rename an asset (and related files) to a new name
	/// </summary>
	public static bool RenameAsset( Asset asset, string newName, bool overwrite = false )
	{
		string newPath = Path.Combine( Path.GetDirectoryName( asset.AbsolutePath ), newName.GetFilenameSafe() );
		return MoveAsset( asset, newPath, overwrite );
	}

	/// <summary>
	/// Moves an asset (and related files) to a new path.
	/// </summary>
	public static bool MoveAsset( Asset asset, string path, bool overwrite = false )
	{
		path = path?.Trim().NormalizeFilename( false );

		if ( string.IsNullOrEmpty( path ) )
			return false;

		var oldPath = asset.AbsolutePath;

		if ( oldPath.EndsWith( "_c" ) ) oldPath = oldPath[..^2];
		if ( path.EndsWith( "_c" ) ) path = path[..^2];

		if ( string.Equals( oldPath, path, StringComparison.OrdinalIgnoreCase ) )
		{
			// we're just changing the capitalisation
			overwrite = true;
		}
		else if ( !overwrite )
		{
			// check if it's gunna succeed first so we don't end up with a half moved asset
			foreach ( var ext in Asset.RelatedFileExts )
			{
				if ( !File.Exists( path + ext ) ) continue;

				Log.Error( $"Cannot move asset, '{path + ext}' already exists!" );
				return false;
			}

			if ( HasSourceData( asset ) && SourceData.Files( path ).FirstOrDefault() is { } data )
			{
				Log.Error( $"Cannot move asset, '{data}' already exists!" );
				return false;
			}
		}

		// TODO: Remove this once we have FileSystem.DeferChanges()
		FileWatch.SuppressWatchers = RealTime.Now + 999;

		try
		{
			Transfer( asset, oldPath, path, Asset.RelatedFileExts.Select( x => (oldPath + x, path + x) ), move: true );
		}
		finally
		{
			FileWatch.SuppressWatchers = RealTime.Now;
		}

		return true;
	}

	// Anything else's folder with a name like that is somebody's own
	static bool HasSourceData( Asset asset ) => asset.AssetType?.IsGameResource == true;

	// All of it, or none of it if it throws. The asset's own file is the first of the files, and goes last: wherever that is if the
	// editor is stopped part way, all its data is there too
	static void Transfer( Asset asset, string from, string to, IEnumerable<(string From, string To)> files, bool move )
	{
		if ( Path.GetDirectoryName( Path.GetFullPath( to ) ) is var directory && !Directory.Exists( directory ) )
			throw new DirectoryNotFoundException( $"Directory '{directory}' doesn't exist" );

		var hasData = HasSourceData( asset ) && !FileTransaction.IsSamePath( from, to );
		try
		{
			using var changes = new FileTransaction();
			if ( hasData )
			{
				foreach ( var file in SourceData.Files( to ).ToArray() ) changes.Remove( file );
				foreach ( var (file, target) in SourceData.Files( from, to ).ToArray() )
				{
					Directory.CreateDirectory( Path.GetDirectoryName( target ) );
					changes.Copy( file, target );
					if ( move ) changes.Remove( file );
				}
			}

			foreach ( var (file, target) in files.Reverse() )
			{
				if ( !File.Exists( file ) || hasData && file == from + "_d" ) continue;

				if ( move ) changes.Move( file, target );
				else changes.Copy( file, target );
			}

			changes.Keep();
		}
		finally
		{
			if ( hasData )
			{
				SourceData.RemoveEmptyFolders( from );
				SourceData.RemoveEmptyFolders( to );
			}
		}
	}

	/// <summary>
	/// Create a copy of an asset (and related files) on a new path.
	/// </summary>
	public static bool CopyAsset( Asset asset, string path, bool overwrite = false )
		=> CopyAsset( asset, path, overwrite, rebuildFromSource: false );

	public static bool CopyAsset( Asset asset, string path, bool overwrite, bool rebuildFromSource )
	{
		path = path?.Trim();

		if ( string.IsNullOrEmpty( path ) )
			return false;

		var oldPath = asset.AbsolutePath;

		if ( oldPath.EndsWith( "_c" ) ) oldPath = oldPath[..^2];
		if ( path.EndsWith( "_c" ) ) path = path[..^2];

		if ( FileTransaction.IsSamePath( oldPath, path ) )
		{
			Log.Error( $"Cannot copy asset, '{path}' is the same file!" );
			return false;
		}

		if ( !overwrite )
		{
			// check if it's gunna succeed first so we don't end up with a half copied asset
			foreach ( var ext in Asset.RelatedFileExts )
			{
				if ( !File.Exists( path + ext ) ) continue;

				Log.Error( $"Cannot copy asset, '{path + ext}' already exists!" );
				return false;
			}

			if ( HasSourceData( asset ) && SourceData.Files( path ).FirstOrDefault() is { } data )
			{
				Log.Error( $"Cannot copy asset, '{data}' already exists!" );
				return false;
			}
		}

		// TODO: Remove this once we have FileSystem.DeferChanges()
		FileWatch.SuppressWatchers = RealTime.Now + 999;

		try
		{
			var rebuild = rebuildFromSource && asset.HasSourceFile;
			Transfer( asset, oldPath, path, Asset.RelatedFileExts.Where( x => !rebuild || x != "_c" ).Select( x => (oldPath + x, path + x) ), move: false );
			if ( rebuild ) FileTransaction.TryDelete( path + "_c" );
		}
		finally
		{
			FileWatch.SuppressWatchers = RealTime.Now;
		}

		return true;
	}

	/// <summary>
	/// Copies an asset's source, with its binary data, to a directory, or what's compiled if that's all there is
	/// </summary>
	public static void CopyAssetToDirectory( Asset asset, string directory, bool overwrite = true )
	{
		var absoluteSource = asset.GetSourceFile( true );
		var absoluteCompiled = asset.GetCompiledFile( true );

		// What's compiled says it's from the original, so it would be taken as up to date whatever happened to the copy
		var hasSource = System.IO.File.Exists( absoluteSource );
		string[] related = hasSource ? [absoluteSource, absoluteSource + "_d"] : [absoluteCompiled];
		var files = related.Where( System.IO.File.Exists ).Select( x => (From: x, To: GetDestinationPath( x, directory )) ).ToArray();

		// It's there already
		if ( files.Length == 0 || FileTransaction.IsSamePath( files[0].From, files[0].To ) )
			return;

		var (from, to) = files[0];
		if ( !overwrite && files.Select( x => x.To ).Concat( HasSourceData( asset ) ? SourceData.Files( to ) : [] ).FirstOrDefault( System.IO.File.Exists ) is { } existing )
			throw new IOException( $"'{existing}' already exists" );

		Transfer( asset, from, to, files, move: false );
		if ( hasSource ) FileTransaction.TryDelete( to + "_c" );
	}

	public static Task<bool> PutAsync( Stream fileStream, string endpoint, Sandbox.Utility.DataProgress.Callback progress = null, CancellationToken token = default )
	{
		try
		{
			return Sandbox.Utility.Web.PutAsync( fileStream, endpoint, token, progress );
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"PutAsync failed: {e.Message}" );
			return Task.FromResult( false );
		}
	}

	public static Task<bool> DownloadAsync( string url, string targetfile, Sandbox.Utility.DataProgress.Callback progress = null, CancellationToken token = default )
	{
		try
		{
			return Sandbox.Utility.Web.DownloadFile( url, targetfile, token, progress );
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"DownloadAsync failed: {e.Message}" );
			return Task.FromResult( false );
		}
	}

	/// <summary>
	/// People are lazy and will be calling this all the time if we let them. Lets keep it hidden for as long as possible
	/// </summary>
	internal static void RedrawActiveWindow()
	{
		WidgetInput.ActiveWindow?.UpdateTree();
	}

	public static SceneWorld CreateSceneWorld()
	{
		return new SceneWorld() { IsTransient = false };
	}

	/// <summary>
	/// Creates an isolated scene for editor previews, with runtime animation and physics
	/// but without game-defined systems or the project's system scene.
	/// </summary>
	public static Scene CreatePreviewScene()
	{
		return new Scene( isEditor: false, includeGameSystems: false ) { WantsSystemScene = false };
	}

	static SoundHandle lastSound;

	/// <summary>
	/// Stop a sound playing from an asset preview
	/// </summary>
	public static void StopAssetSound()
	{
		lastSound?.Stop();
		lastSound = null;
	}

	/// <summary>
	/// Plays an asset sound in 2d space
	/// </summary>
	public static bool PlayAssetSound( Asset asset )
	{
		StopAssetSound();

		if ( asset == null )
			return false;

		var compiledFile = asset.GetCompiledFile( false );
		if ( string.IsNullOrEmpty( compiledFile ) )
		{
			asset.Compile( false );
			return false;
		}

		if ( asset.AssetType == AssetType.SoundFile )
		{
			var foundFile = SoundFile.Load( compiledFile );
			if ( foundFile is null )
				return false;

			return PlayAssetSound( foundFile );
		}
		else if ( asset.AssetType == AssetType.SoundEvent )
		{
			var foundFile = SoundEvent.Load<SoundEvent>( compiledFile );
			if ( foundFile is null )
				return false;

			return PlayAssetSound( foundFile );
		}

		return false;
	}

	/// <summary>
	/// Plays an asset sound in 2d space
	/// </summary>
	public static bool PlayAssetSound( SoundEvent file )
	{
		StopAssetSound();

		if ( file is null )
			return false;

		lastSound = Sound.Play( file );

		if ( lastSound.IsValid() )
		{
			lastSound.ListenLocal = true;
			lastSound.Position = Vector3.Forward * 64.0f;
		}

		return lastSound.IsValid();
	}

	/// <summary>
	/// Plays an asset sound in 2d space
	/// </summary>
	public static bool PlayAssetSound( SoundFile file )
	{
		StopAssetSound();

		if ( file is null )
			return false;

		lastSound = Sound.PlayFile( file, 0.5f, 1.0f );

		if ( lastSound.IsValid() )
		{
			lastSound.ListenLocal = true;
			lastSound.Position = Vector3.Forward * 64.0f;
		}

		return lastSound.IsValid();
	}

	/// <summary>
	/// Plays a sound event
	/// </summary>
	public static SoundHandle PlaySound( string sound, float startTime = 0.0f )
	{
		var foundFile = SoundFile.Load( sound );
		if ( foundFile is null )
			return null;

		var s = Sound.PlayFile( foundFile );
		s.Time = startTime;
		s.ListenLocal = true;
		s.Position = Vector3.Forward * 64.0f;

		return s;
	}

	/// <summary>
	/// Plays a sound via the OS, which is the way you play a sound if you
	/// want it to be heard when the game is tabbed away
	/// </summary>
	public static bool PlayRawSound( string file )
	{
		var fullPath = EngineFileSystem.Assets.GetFullPath( file );
		if ( fullPath == null ) fullPath = EngineFileSystem.CoreContent.GetFullPath( file );

		if ( fullPath == null )
			return false;

		AudioNative.PlaySoundAtOSLevel( fullPath );
		return true;
	}

	/// <summary>
	/// Delete the cached package info. This will cause any future requests to get fresh information
	/// from the backend. This is useful if you just updated something and want to see the changes.
	/// </summary>
	public static void ClearPackageCache()
	{
		Package.ClearCache();
	}

	/// <summary>
	/// Create an unlimited web surface
	/// </summary>
	public static WebSurface CreateWebSurface()
	{
		return new WebSurface( false );
	}

	/// <summary>
	/// Get a serialized object for this object. Because you're in the editor, this is an
	/// unrestricted object, we aren't whitelisting or using TypeLibrary.
	/// </summary>
	public static SerializedObject GetSerializedObject( object obj )
	{
		return new ReflectionSerializedObject( obj );
	}

	/// <summary>
	/// Create a video writer
	/// </summary>
	public static VideoWriter CreateVideoWriter( string path, VideoWriter.Config config )
	{
		return new VideoWriter( path, config );
	}

	/// <summary>
	/// Capture a file material with its textures loaded directly, independent of the scene's streamed mips.
	/// The preview and its textures are only valid during the callback.
	/// </summary>
	public static void WithPreloadedTextures( Material material, Action<Material> capture )
	{
		Borealis.Source2.Materials.MaterialFile file = null;
		try
		{
			if ( material is { ChangedInCode: false, FilePath: { Length: > 0 } path } && ShaderServices.Content()?.TryRead( path ) is { } data )
				file = Borealis.Source2.Materials.MaterialFile.Read( data );
		}
		catch ( Exception e ) when ( e is System.IO.InvalidDataException or IOException )
		{
			// Fall back to the live material if the compiled file is being replaced.
		}

		if ( file?.Textures is not { Count: > 0 } || material.CreateCopy() is not { } preview )
		{
			capture( material );
			return;
		}

		var textures = new Dictionary<string, Texture>( StringComparer.OrdinalIgnoreCase );
		try
		{
			foreach ( var (name, filePath) in file.Textures )
			{
				if ( string.IsNullOrEmpty( filePath ) ) continue;
				if ( !textures.TryGetValue( filePath, out var texture ) )
					textures[filePath] = texture = Texture.LoadCompiled( filePath, Guid.Empty );

				if ( texture is { IsError: false } ) preview.Set( name, texture );
			}

			capture( preview );
		}
		finally
		{
			preview.ReleaseCopy();
			foreach ( var texture in textures.Values ) texture?.Dispose();
		}
	}

	/// <summary>
	/// Force textures to load fully when loading a model etc.. The drawing device loads every texture whole, so there's
	/// nothing to turn off (Source 2's empty device streams nothing).
	/// </summary>
	public static IDisposable DisableTextureStreaming() => new DisposeAction( () => { } );

	/// <summary>
	/// Quit the whole engine
	/// </summary>
	/// <param name="toLauncher">Open the launcher on exit, if it's not already open.</param>
	public static void Quit( bool toLauncher = false )
	{
		if ( toLauncher && restartOnExit is null )
		{
			ProcessStartInfo info = new ProcessStartInfo( NetCore.GetExecutablePath( "sbox-launcher" ) );
			info.WorkingDirectory = System.Environment.CurrentDirectory;

			restartOnExit = info;
		}

		Sandbox.Application.Exit();
	}

	/// <summary>
	/// Used for shadergraph. Always true: Borealis.Vulkan draws on Vulkan.
	/// </summary>
	public static bool IsVulkan => true;

	/// <summary>
	/// True if we're currently recording a video (using the video command, or F6)
	/// </summary>
	public static bool IsRecordingVideo => ScreenRecorder.IsRecording();

	/// <summary>
	/// Display a modal dialog message. This is a blocking call.
	/// </summary>
	public static void DisplayDialog( string title, string message, string okay = "Okay", string icon = "⚠️", Widget parent = null )
	{
		var popup = new PopupDialogWidget( icon );

		popup.WindowTitle = title;
		popup.MessageLabel.Text = message;

		popup.ButtonLayout.AddStretchCell();
		popup.ButtonLayout.Add( new Button.Primary( okay ) { Clicked = () => popup.Destroy() } );

		popup.SetModal( true, true );
		popup.Hide();
		popup.Show();

		// todo - find window for parent and center to window
	}

	/// <summary>
	/// Display a modal dialog message. This is a blocking call.
	/// </summary>
	public static void DisplayDialog( string title, string message, string noLabel, string yesLabel, Action action, string icon = "❓", Widget parent = null )
	{
		var popup = new PopupDialogWidget( icon );

		popup.WindowTitle = title;
		popup.MessageLabel.Text = message;

		popup.ButtonLayout.AddStretchCell();
		popup.ButtonLayout.Add( new Button( noLabel ) { Clicked = () => { popup.Destroy(); } } );
		popup.ButtonLayout.Add( new Button.Primary( yesLabel ) { Clicked = () => { popup.Destroy(); action(); } } );

		popup.SetModal( true, true );
		popup.Hide();
		popup.Show();
	}

	/// <summary>
	/// Show a popup control sheet for this. You should set parent to the control from this this sheet is created.
	/// If you do that properly, when that control is deleted, this popup will get deleted too. If you set it to null
	/// then the control sheet will stay open until it's closed.
	/// </summary>
	public static Widget OpenControlSheet( SerializedObject so, Widget parent, bool createWindow = true )
	{
		var originalType = so.Targets.FirstOrDefault()?.GetType() ?? null;
		if ( originalType is null ) return null;

		// Store a list of types to check (including original and base types)
		var typesToCheck = new List<Type>();
		var currentType = originalType;

		// Build list of types to check while maintaining reference to original type
		while ( currentType is not null )
		{
			typesToCheck.Add( currentType );
			currentType = currentType.BaseType;
		}

		foreach ( var typeToCheck in typesToCheck )
		{
			// Make IPopupEditor<T> with the original target type
			var genericType = typeof( IPopupEditor<> ).MakeGenericType( typeToCheck );

			bool IsSpecificEditor( TypeDescription widgetType )
			{
				var interfaces = widgetType.Interfaces
					.Where( x => x.IsGenericType )
					.ToList();

				//
				// This is somehow necessary because GetInterfaces() lists out System.Object, and TextureGenerator for TextureGeneratorPopup
				//

				var mostSpecificInterface = interfaces.FirstOrDefault( x =>
					x.GetGenericTypeDefinition() != typeof( IPopupEditor<> ) &&
					x.GetGenericArguments().Any( arg => arg != typeof( object ) && arg.IsAssignableTo( typeToCheck ) ) );

				var isSpecific = mostSpecificInterface != null;
				return isSpecific;
			}

			// Find any Widgets that implement it
			var allWidgets = EditorTypeLibrary.GetTypes<Widget>()
				.Where( x => x.Interfaces.Contains( genericType ) )
				.ToList();

			var list = allWidgets
				.OrderByDescending( x => IsSpecificEditor( x ) )
				.ThenBy( x => x.Name )
				.ToList();

			var found = list.FirstOrDefault();

			if ( found is not null )
			{
				try
				{
					var editor = found.Create<Widget>( [so, parent] );

					if ( createWindow )
					{
						var window = new PopupEditorWindow( parent );
						window.Layout.Add( editor );

						window.WindowTitle = $"Editing {so.TypeTitle}";
						window.SetWindowIcon( so.TypeIcon ?? "edit_note" );

						if ( so.ParentProperty is not null )
						{
							window.WindowTitle = $"Editing {so.ParentProperty.DisplayName} ({so.TypeTitle})";
						}

						window.ShowWindowAtCursor();
					}

					return editor;
				}
				catch ( System.Exception e )
				{
					Log.Error( e, $"Exception when creating {found.FullName}( SerializedObject target, Widget parent )" );
				}
			}
		}

		Log.Warning( $"OpenControlSheet - No editor found for {originalType.Name}" );
		return default;
	}

	/// <summary>
	/// Gets every search path seperated by ;
	/// </summary>
	public static string GetSearchPaths()
	{
		return EngineGlobal.GetGameSearchPath();
	}

	public static IEnumerable<string> FontFamilies => FontManager.Instance.FontFamilies;

	/// <summary>
	/// Access to the client's render settings
	/// </summary>
	public static RenderSettings RenderSettings => Sandbox.Engine.Settings.RenderSettings.Instance;

	/// <summary>
	/// The graphics preset this machine should start on.
	/// </summary>
	public static GraphicsPreset DetectGraphicsPreset() => Sandbox.Engine.Settings.RenderSettings.DetectPreset();

	/// <summary>
	/// Which preset the current settings add up to, or Custom if they don't match one.
	/// </summary>
	public static GraphicsPreset CurrentGraphicsPreset => RenderSettings.MatchPreset();

	/// <summary>
	/// Write every setting a graphics preset covers.
	/// </summary>
	public static void ApplyGraphicsPreset( GraphicsPreset preset )
	{
		RenderSettings.ApplyPreset( preset );
		RenderSettings.Apply();
	}

	/// <summary>
	/// Some assets are kv3, we want to convert them to json
	/// </summary>
	public static string KeyValues3ToJson( string kvString )
	{
		var kv = EngineGlue.LoadKeyValues3( kvString );
		if ( kv.IsNull ) return null;

		var json = EngineGlue.KeyValues3ToJson( kv );
		kv.DeleteThis();

		return json;
	}

	/// <summary>
	/// Write json back out as kv3, so an asset we read with <see cref="KeyValues3ToJson"/> stays
	/// in the format the rest of the tools expect.
	/// </summary>
	public static bool JsonToKeyValues3File( string filePath, string json )
	{
		var kv = EngineGlue.JsonToKeyValues3( json );
		if ( kv.IsNull ) return false;

		var saved = kv.SaveToFile( filePath );
		kv.DeleteThis();

		return saved;
	}

	/// <summary>
	/// Some old ass assets are keyvalues (1). Convert them to Json so we can use them.
	/// </summary>
	public static string KeyValues1ToJson( string kvString )
	{
		return EngineGlue.KeyValuesToJson( kvString );
	}

	public static Pixmap GetFileThumbnail( string filePath, int width, int height )
	{
		return FileIcons.Get( filePath, width, height );
	}

	/// <summary>
	/// Restarts the editor with the same project.
	/// </summary>
	public static void RestartEditor()
	{
		ProcessStartInfo info = new ProcessStartInfo( NetCore.GetExecutablePath( "sbox-dev" ), $"{Environment.CommandLine} -project \"{Project.Current.ConfigFilePath}\"" );
		info.UseShellExecute = OperatingSystem.IsWindows();
		info.CreateNoWindow = true;
		info.WorkingDirectory = System.Environment.CurrentDirectory;

		// Started once we've exited and saved our cookies, so the new editor restores the open scenes and layout.
		// Closing can wait on the unsaved changes dialog, or be cancelled there.
		restartOnExit = info;

		EditorWindow.Close();
	}

	static ProcessStartInfo restartOnExit;

	internal static ProcessStartInfo PendingRestart => restartOnExit;

	/// <summary>
	/// Don't restart when we exit after all, because closing the editor was cancelled.
	/// </summary>
	internal static void CancelRestart() => restartOnExit = null;

	/// <summary>
	/// Take any queued restart process so it can be launched once, or null if none is pending.
	/// </summary>
	internal static ProcessStartInfo TakePendingRestart()
	{
		var info = restartOnExit;
		restartOnExit = null;
		return info;
	}

	/// <summary>
	/// Start the new editor or launcher queued by <see cref="RestartEditor"/> or <see cref="Quit"/>,
	/// once we've finished tearing down audio, SDL, and native engine handles.
	/// </summary>
	internal static void RestartIfRequested()
	{
		if ( TakePendingRestart() is not { } info ) return;

		Process.Start( info );
	}

	/// <summary>
	/// Open a dialog prompt asking the user to restart the editor.
	/// </summary>
	/// <param name="message"></param>
	/// <param name="title"></param>
	public static void RestartEditorPrompt( string message, string title = "Restart Editor" )
	{
		Dialog.AskConfirm( RestartEditor, message, title, "Restart" );
	}

	/// <summary>
	/// Checks if a given folder is a code folder, e.g. [project root]/Code
	/// </summary>
	/// <param name="fullPath"></param>
	/// <returns></returns>
	public static bool IsCodeFolder( string fullPath )
	{
		if ( fullPath == null )
			throw new ArgumentNullException( nameof( fullPath ) );

		if ( fullPath.Length == 0 )
			return false;

		var normalizedPath = Path.GetFullPath( fullPath ).TrimEnd( Path.DirectorySeparatorChar );

		foreach ( var project in Project.All )
		{
			var projectCodePath = project.GetCodePath();
			if ( string.IsNullOrEmpty( projectCodePath ) )
				continue;

			var normalizedProjectPath = Path.GetFullPath( projectCodePath ).TrimEnd( Path.DirectorySeparatorChar );

			if ( normalizedPath.Equals( normalizedProjectPath, StringComparison.OrdinalIgnoreCase ) ||
				normalizedPath.StartsWith( normalizedProjectPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) )
			{
				return true;
			}
		}

		return false;
	}

	/// <summary>
	/// Checks if a given file is a code file
	/// </summary>
	/// <param name="fullPath"></param>
	/// <returns></returns>
	public static bool IsCodeFile( string fullPath )
	{
		return Path.GetExtension( fullPath ).Equals( ".cs", StringComparison.OrdinalIgnoreCase ) ||
			Path.GetExtension( fullPath ).Equals( ".scss", StringComparison.OrdinalIgnoreCase ) ||
			Path.GetExtension( fullPath ).Equals( ".razor", StringComparison.OrdinalIgnoreCase );
	}

	/// <summary>
	/// Gets the source location for the given scene, used by action graph stack traces,
	/// and so the action graph editor knows which asset to save when editing a graph.
	/// </summary>
	public static ISourceLocation GetSourceLocation( this Scene scene )
	{
		return scene.OverrideSourceLocation ?? scene.Source?.SerializationOptions.SourceLocation;
	}

	/// <summary>
	/// Tries to find a project based on a given directory.
	/// </summary>
	public static Project FindProjectByDirectory( string fullPath )
	{
		if ( fullPath == null )
			throw new ArgumentNullException( nameof( fullPath ) );

		if ( fullPath.Length == 0 )
			return null;

		var normalizedPath = Path.GetFullPath( fullPath ).TrimEnd( Path.DirectorySeparatorChar );

		foreach ( var project in Project.All.OrderByDescending( x => x.GetRootPath().Length ) )
		{
			var projectCodePath = project.GetRootPath();
			if ( string.IsNullOrEmpty( projectCodePath ) )
				continue;

			var normalizedProjectPath = Path.GetFullPath( projectCodePath ).TrimEnd( Path.DirectorySeparatorChar );

			if ( normalizedPath.Equals( normalizedProjectPath, StringComparison.OrdinalIgnoreCase ) ||
				normalizedPath.StartsWith( normalizedProjectPath + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase ) )
			{
				return project;
			}
		}

		return null;
	}

	/// <summary>
	/// Gets a GameObjectSystem from its type
	/// </summary>
	/// <param name="scene"></param>
	/// <param name="fromType"></param>
	/// <returns></returns>
	public static GameObjectSystem GetGameObjectSystem( Scene scene, TypeDescription fromType )
	{
		return scene.GetSystemByType( fromType );
	}

	/// <summary>
	/// Compile a fucking shader. Takes a .shader file and compiles it.
	/// </summary>
	public static async Task<ShaderCompile.Results> CompileShader( string localPath, ShaderCompileOptions options, CancellationToken token = default )
	{
		if ( string.IsNullOrWhiteSpace( localPath ) )
			throw new ArgumentNullException( nameof( localPath ) );

		var path = FileSystem.Content.GetFullPath( localPath );

		ShaderUpgrade.WarnIfLegacy( path, localPath );
		var result = await ShaderCompile.Compile( path, localPath, options, token );

		// A Slang .shader compiles with the project's Slang, into its SLGC .shader_c: never handed over as vfx's
		if ( result.Slang )
		{
			GameSlangShaders.Changed( localPath );
			return result;
		}

		if ( result.Success )
		{
			// A device of its own (Borealis.Vulkan) keeps what it loaded until it's given the new file
			if ( RenderBackend.TakesCompiledShaders && (result.CompiledShader ?? (File.Exists( path + "_c" ) ? await File.ReadAllBytesAsync( path + "_c", token ) : null)) is { } compiled )
				RenderBackend.ShaderCompiledEverywhere( localPath, compiled );

			ConsoleSystem.Run( $"mat_reloadshaders {localPath}" );
		}

		return result;
	}

	// TODO: Just use one function and check if it's a full path already
	public static async Task<ShaderCompile.Results> CompileShader( BaseFileSystem fs, string localPath, ShaderCompileOptions options, CancellationToken token = default )
	{
		if ( string.IsNullOrWhiteSpace( localPath ) )
			throw new ArgumentNullException( nameof( localPath ) );

		var path = fs.GetFullPath( localPath );

		return await ShaderCompile.Compile( path, localPath, options, token );
	}

	public static Asset GetAssetFromProject( Project project )
	{
		return project.ProjectSourceObject as Asset;
	}

	/// <summary>
	/// Finds a component in the scene and selects it in the editor
	/// </summary>
	/// <param name="component"></param>
	public static void FindInScene( Component component )
	{
		if ( !component.IsValid() )
			return;

		var go = component.GameObject;

		FindInScene( go );
	}

	/// <summary>
	/// Finds a GameObject in the scene and selects it in the editor
	/// </summary>
	/// <param name="go"></param>
	public static void FindInScene( GameObject go )
	{
		if ( !go.IsValid() )
			return;

		var session = SceneEditorSession.Resolve( go );
		using var scene = session.Scene.Push();
		using ( session.UndoScope( $"Selected {go}" ).Push() )
		{
			session.Selection.Set( go );
		}
	}
}


/// <summary>
/// This is created using EditorUtility.OpenControlSheet
/// </summary>
class PopupEditorWindow : Widget
{
	public PopupEditorWindow( Widget parent ) : base( parent )
	{
		Size = new Vector2( 500, 500 );
		DeleteOnClose = true;
		Layout = Layout.Column();
		WindowFlags = WindowFlags.Tool | WindowFlags.Customized | WindowFlags.WindowSystemMenuHint | WindowFlags.CloseButton;

		Width = 400;

		ShowWindowAtCursor();
	}

	public virtual void ShowWindowAtCursor()
	{
		Show();

		Position = Application.CursorPosition - new Vector2( Width * 0.5f, 3 );
		UpdateGeometry();
		ConstrainToScreen();

		Focus();
	}

	protected override void OnKeyPress( KeyEvent e )
	{
		if ( e.Key == KeyCode.Escape )
		{
			Close();
			e.Accepted = true;
			return;
		}

		base.OnKeyPress( e );
	}
}
