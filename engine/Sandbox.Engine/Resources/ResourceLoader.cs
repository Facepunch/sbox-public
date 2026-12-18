using Sandbox.Diagnostics;
using Sandbox.Engine;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;

namespace Sandbox;

internal static class ResourceLoader
{
	internal readonly record struct ResourceMount( BaseFileSystem FileSystem, string Title = null );

	private readonly record struct EnumeratedMount( BaseFileSystem FileSystem, string Title, IReadOnlyList<string> Files );

	internal readonly record struct LoadOptions
	{
		public CancellationToken Token { get; init; }
		public bool ReloadExisting { get; init; }
		public Package SourcePackage { get; init; }
		public Task<List<string>> PreEnumeratedFiles { get; init; }
		public Func<string, bool> IncludeExtension { get; init; }
		public Task<ScriptSystem.PreparedScriptFiles> ScriptPreparation { get; init; }
		public Action<BaseFileSystem, IReadOnlyList<string>> OnMountEnumerated { get; init; }
	}

	// Native resource extensions (with _c suffix) not covered by AssetTypeAttribute.
	private static readonly HashSet<string> NativeExtensions = new( StringComparer.OrdinalIgnoreCase )
	{
		".vmat_c", ".vmdl_c", ".vtex_c", ".shader_c", ".vanmgrph_c", ".ag_c", ".anim_c", ".skel_c"
	};

	/// Registers resource paths into PathIndex without loading them, for any file whose
	/// extension is in <paramref name="extensions"/>. Called during LoadAllGameResource.
	private static void RegisterPaths( List<string> files, HashSet<string> extensions )
	{
		var lookup = extensions.GetAlternateLookup<ReadOnlySpan<char>>();
		foreach ( var file in files )
		{
			if ( !lookup.Contains( System.IO.Path.GetExtension( file.AsSpan() ) ) )
				continue;

			// RegisterPath calls FixPath internally, which strips the _c suffix.
			Game.Resources.RegisterPath( file );
		}
	}

	static readonly ProfileScope FindFilesScope = new( "ResourceLoader.FindFiles" );
	static readonly ProfileScope RegisterPathsScope = new( "ResourceLoader.RegisterPaths" );
	static readonly ProfileScope GetAssetTypesScope = new( "ResourceLoader.GetAssetTypes" );
	static readonly ProfileScope LoadUncompiledScope = new( "ResourceLoader.LoadUncompiled" );
	static readonly ProfileScope PublishScriptsScope = new( "ResourceLoader.PublishScripts" );
	static readonly ProfileScope LoadCompiledScope = new( "ResourceLoader.LoadCompiled" );
	static readonly ProfileScope PostLoadScope = new( "ResourceLoader.PostLoad" );
	static readonly ProfileScope PostLoadOneScope = new( "GameResource.PostLoad" );

	/// <summary>
	/// Every file in a filesystem, or none once it's disposed. Safe on any thread.
	/// </summary>
	internal static List<string> ListFiles( BaseFileSystem fileSystem )
	{
		using var scope = FindFilesScope.Start();
		try
		{
			return fileSystem.FindFiles( "/", "*", true );
		}
		catch ( Exception ) when ( !fileSystem.IsValid )
		{
			return [];
		}
	}

	private static Dictionary<string, AssetTypeAttribute> GetAssetTypes()
	{
		using var scope = GetAssetTypesScope.Start();
		return GlobalContext.Current.TypeLibrary.GetAttributes<AssetTypeAttribute>().DistinctBy( x => x.Extension )
			.ToDictionary( x => x.RuntimeExtension, x => x, StringComparer.OrdinalIgnoreCase );
	}

	internal static void LoadAllGameResource( BaseFileSystem fileSystem, bool reloadExisting = false, Package sourcePackage = null )
	{
		var types = GetAssetTypes();

		var allFiles = ListFiles( fileSystem );

		// Union GameResource extensions with native-only ones so PathIndex covers everything.
		var allExtensions = new HashSet<string>( types.Keys, StringComparer.OrdinalIgnoreCase );
		allExtensions.UnionWith( NativeExtensions );

		RegisterPaths( allFiles, allExtensions );
		var options = new LoadOptions { ReloadExisting = reloadExisting, SourcePackage = sourcePackage };
		EnumeratedMount[] mounts = [new EnumeratedMount( fileSystem, null, allFiles )];
		types = LoadUncompiledResources( mounts, types, options );

		var allResources = new List<GameResource>();
		using var compiled = new CompiledResources( mounts, types, options );

		for ( int i = 0; i < compiled.Count; i++ )
		{
			if ( compiled.LoadNext() is { } resource )
				allResources.Add( resource );
		}

		//
		// When we're loading a bunch of GameResource we defer their PostLoad until everything is loaded.
		// Everyone is gonna wanna do Resource.Get<>() within their PostLoad and not care about load order.
		// This keeps things intuitive for end users.
		//
		foreach ( var resource in allResources )
		{
			PostLoad( resource );
		}

		foreach ( var type in types )
		{
			AddWatcherForType( type.Value );
		}

		// TODO: Check for edited but not saved OR recompiled assets and load in their values on server/client
		// like editing an asset while the gamemode is running would?
	}

	internal static Task LoadAllGameResourceAsync( BaseFileSystem fileSystem, LoadOptions options = default )
		=> LoadAllGameResourceAsync( [new ResourceMount( fileSystem )], options );

	/// <summary>
	/// Loads resources across one or more mounted filesystems, publishing all discovered scripts in a single
	/// CLR generation before deserializing compiled resources and running PostLoad across the batch.
	/// </summary>
	internal static async Task LoadAllGameResourceAsync( IReadOnlyList<ResourceMount> mounts, LoadOptions options = default )
	{
		if ( mounts is null || mounts.Count == 0 )
		{
			return;
		}

		var ct = options.Token;
		var sw = Stopwatch.StartNew();
		var types = GetAssetTypes();

		var allExtensions = new HashSet<string>( types.Keys, StringComparer.OrdinalIgnoreCase );
		allExtensions.UnionWith( NativeExtensions );
		var extensionLookup = allExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

		// List every mount's files on workers at once
		var listings = new Task<List<string>>[mounts.Count];
		for ( int m = 0; m < mounts.Count; m++ )
		{
			var fileSystem = mounts[m].FileSystem;
			listings[m] = mounts.Count == 1 && options.PreEnumeratedFiles is { } preEnumerated
				? preEnumerated
				: Task.Run( () => ListFiles( fileSystem ) );
		}

		var mountFiles = new List<EnumeratedMount>( mounts.Count );

		for ( int m = 0; m < mounts.Count; m++ )
		{
			var mount = mounts[m];
			if ( mount.Title is not null )
			{
				LoadingScreen.Title = $"Loading {mount.Title}";
			}

			ct.ThrowIfCancellationRequested();
			var files = await AwaitOutsideSlice( listings[m], sw );

			using var registerFrames = new FrameSlices( RegisterPathsScope, sw );
			foreach ( var file in files )
			{
				ct.ThrowIfCancellationRequested();
				if ( extensionLookup.Contains( System.IO.Path.GetExtension( file.AsSpan() ) ) )
					Game.Resources.RegisterPath( file );
				if ( registerFrames.FrameIsUsed ) await registerFrames.NextFrame( System.IO.Path.GetFileName( file ) );
			}

			mountFiles.Add( new EnumeratedMount( mount.FileSystem, mount.Title, files ) );
			options.OnMountEnumerated?.Invoke( mount.FileSystem, files );
		}

		ScriptSystem.PreparedScriptFiles preparedScripts = null;
		if ( options.ScriptPreparation is { } preparationTask && GlobalContext.Current != GlobalContext.Menu && !GlobalContext.Current.ReceivesNetworkScripts )
		{
			try
			{
				preparedScripts = await AwaitOutsideSlice( preparationTask.WaitAsync( ct ), sw );
			}
			catch ( OperationCanceledException ) when ( ct.IsCancellationRequested )
			{
				throw;
			}
			catch ( Exception ex ) when ( ex is not OutOfMemoryException )
			{
				Log.Warning( ex, "Background script preparation failed; falling back to synchronous preparation." );
				preparedScripts = null;
			}
		}

		types = LoadUncompiledResources( mountFiles, types, options, preparedScripts );

		var allResources = new List<GameResource>();
		using var compiled = new CompiledResources( mountFiles, types, options );
		string title = null;

		using var compiledFrames = new FrameSlices( LoadCompiledScope, sw );
		for ( int i = 0; i < compiled.Count; i++ )
		{
			ct.ThrowIfCancellationRequested();
			LoadProgress.Report( (double)i / compiled.Count );

			if ( compiled[i].Title is { } mountTitle && mountTitle != title )
			{
				title = mountTitle;
				LoadingScreen.Title = $"Loading {title}";
			}

			if ( compiled.LoadNext() is { } resource )
				allResources.Add( resource );

			if ( compiledFrames.FrameIsUsed ) await compiledFrames.NextFrame( System.IO.Path.GetFileName( compiled[i].File ) );
		}

		compiledFrames.Dispose();

		using var postLoadFrames = new FrameSlices( PostLoadScope, sw );
		foreach ( var resource in allResources )
		{
			ct.ThrowIfCancellationRequested();
			PostLoad( resource );
			if ( postLoadFrames.FrameIsUsed ) await postLoadFrames.NextFrame( System.IO.Path.GetFileName( resource.ResourcePath ) );
		}

		postLoadFrames.Dispose();

		LoadingScreen.Subtitle = null;

		foreach ( var type in types )
			AddWatcherForType( type.Value );
	}

	/// <summary>
	/// Reconciles scripts, GameResources and indexed paths after a mount has been removed from
	/// <see cref="EngineFileSystem.Mounted"/>. Paths still provided by another remaining mount are reloaded
	/// so shadowed assets are restored; paths no longer present are unregistered and removed.
	/// </summary>
	internal static void UnloadMountResources( IReadOnlyCollection<string> files, CancellationToken token = default )
	{
		ThreadSafe.AssertIsMainThread();
		if ( files is null || files.Count == 0 )
		{
			NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
			return;
		}

		var fs = EngineFileSystem.Mounted;
		var types = GetAssetTypes();
		var typesByExtension = types.GetAlternateLookup<ReadOnlySpan<char>>();
		var nativeExtensions = NativeExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

		var restoredScripts = new Dictionary<string, string>( StringComparer.Ordinal );
		var removedScripts = new List<string>();
		var uncompiledToReconcile = new List<(AssetTypeAttribute Type, string Path)>();
		var compiledToReconcile = new List<(AssetTypeAttribute Type, string Path)>();
		var nativePathsToCheck = new List<string>();

		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		foreach ( var rawPath in files )
		{
			token.ThrowIfCancellationRequested();
			if ( string.IsNullOrWhiteSpace( rawPath ) ) continue;

			var normalized = rawPath.NormalizeFilename();
			if ( !seen.Add( normalized ) ) continue;

			var ext = System.IO.Path.GetExtension( normalized.AsSpan() );
			if ( typesByExtension.TryGetValue( ext, out var type ) )
			{
				if ( type.TargetType == typeof( ScriptResource ) )
				{
					if ( GlobalContext.Current != GlobalContext.Menu && !GlobalContext.Current.ReceivesNetworkScripts )
					{
						if ( fs is not null && fs.FileExists( normalized ) )
						{
							if ( LoadUncompiledResource( type, normalized, fs, reloadExisting: true ) is ScriptResource script )
							{
								restoredScripts[script.ResourcePath] = script.Source;
							}
						}
						else
						{
							var fixedPath = Resource.FixPath( normalized );
							if ( Game.Resources.Get<Resource>( fixedPath ) is { } existingScript )
							{
								Game.Resources.Unregister( existingScript );
							}
							Game.Resources.UnregisterPath( fixedPath );
							removedScripts.Add( fixedPath );
						}
					}
				}
				else if ( type.IsUncompiled )
				{
					uncompiledToReconcile.Add( (type, normalized) );
				}
				else
				{
					compiledToReconcile.Add( (type, normalized) );
				}
			}
			else if ( nativeExtensions.Contains( ext ) )
			{
				nativePathsToCheck.Add( normalized );
			}
		}

		// Publish script removals/restorations before reconciling GameResources that may depend on script types.
		if ( restoredScripts.Count > 0 || removedScripts.Count > 0 )
		{
			using ( PublishScriptsScope.Start() )
			{
				PublishScriptResources( restoredScripts, removedScripts, prepared: null );
			}
		}

		foreach ( var (type, path) in uncompiledToReconcile )
		{
			token.ThrowIfCancellationRequested();
			if ( fs is not null && fs.FileExists( path ) )
			{
				LoadUncompiledResource( type, path, fs, reloadExisting: true );
			}
			else
			{
				var fixedPath = Resource.FixPath( path );
				if ( Game.Resources.Get<Resource>( fixedPath ) is { } existing )
				{
					if ( existing is GameResource gr )
						gr.DestroyInternal();
					else
						Game.Resources.Unregister( existing );
				}
				Game.Resources.UnregisterPath( fixedPath );
			}
		}

		var restoredResources = new List<GameResource>();
		foreach ( var (type, path) in compiledToReconcile )
		{
			token.ThrowIfCancellationRequested();
			var compiledPath = path.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ? path : path + "_c";
			var logicalPath = Resource.FixPath( compiledPath );

			if ( fs is not null && fs.FileExists( compiledPath ) )
			{
				if ( Game.Resources.LoadGameResource( type, compiledPath, fs, deferPostload: true, knownToExist: true ) is { } reloaded )
				{
					restoredResources.Add( reloaded );
				}
			}
			else
			{
				if ( ResourceLibrary.TryGet<GameResource>( logicalPath, out var existing ) )
				{
					existing.DestroyInternal();
				}
				Game.Resources.UnregisterPath( logicalPath );
			}
		}

		foreach ( var resource in restoredResources )
		{
			token.ThrowIfCancellationRequested();
			PostLoad( resource );
		}

		foreach ( var path in nativePathsToCheck )
		{
			if ( fs is null || !fs.FileExists( path ) )
			{
				Game.Resources.UnregisterPath( path );
			}
		}

		NativeEngine.g_pResourceSystem.ReloadSymlinkedResidentResources();
	}

	/// <summary>
	/// Loads source assets before compiled resources, allowing their declarations to participate in deserialization.
	/// Scripts across all mounts publish together in one batch and execute in path order before other source assets;
	/// ordinary resource loads only read their source.
	/// </summary>
	private static Dictionary<string, AssetTypeAttribute> LoadUncompiledResources( IReadOnlyList<EnumeratedMount> mounts,
		Dictionary<string, AssetTypeAttribute> types, LoadOptions options, ScriptSystem.PreparedScriptFiles awaitedPreparation = null )
	{
		using var scope = LoadUncompiledScope.Start();
		var knownExtensions = types.GetAlternateLookup<ReadOnlySpan<char>>();
		var scripts = new Dictionary<string, string>( StringComparer.Ordinal );
		Dictionary<string, Stack<string>> shadowedSources = null;

		// Clients receive scripts from the host. The menu never runs mounted scripts.
		if ( GlobalContext.Current != GlobalContext.Menu && !GlobalContext.Current.ReceivesNetworkScripts )
		{
			foreach ( var mount in mounts )
			{
				foreach ( var path in mount.Files )
				{
					options.Token.ThrowIfCancellationRequested();
					var extension = System.IO.Path.GetExtension( path.AsSpan() );
					if ( !knownExtensions.TryGetValue( extension, out var type ) || type.TargetType != typeof( ScriptResource ) )
						continue;
					if ( options.IncludeExtension is not null && !options.IncludeExtension( System.IO.Path.GetExtension( path ) ) )
						continue;
					if ( LoadUncompiledResource( type, path, mount.FileSystem, options.ReloadExisting ) is not ScriptResource script )
						continue;

					if ( scripts.TryGetValue( script.ResourcePath, out var previous ) )
					{
						shadowedSources ??= new( StringComparer.Ordinal );
						if ( !shadowedSources.TryGetValue( script.ResourcePath, out var versions ) )
						{
							versions = new Stack<string>();
							shadowedSources.Add( script.ResourcePath, versions );
						}

						versions.Push( previous );
					}

					scripts[script.ResourcePath] = script.Source;
				}
			}
		}

		if ( scripts.Count > 0 )
		{
			options.Token.ThrowIfCancellationRequested();
			using ( PublishScriptsScope.Start() )
			{
				PublishScriptResources( scripts, removed: [], awaitedPreparation, shadowedSources );
			}
			types = GetAssetTypes();
		}

		// Script publication can introduce asset types in any mount. Index their paths before invoking OnLoaded.
		var extensions = types.GetAlternateLookup<ReadOnlySpan<char>>();
		var remaining = new List<(BaseFileSystem FileSystem, AssetTypeAttribute Type, string Path)>();
		foreach ( var mount in mounts )
		{
			var sourceFiles = new List<(AssetTypeAttribute Type, string Path)>();
			foreach ( var path in mount.Files )
			{
				options.Token.ThrowIfCancellationRequested();
				var extension = System.IO.Path.GetExtension( path.AsSpan() );
				if ( !extensions.TryGetValue( extension, out var type ) )
					continue;

				if ( !knownExtensions.ContainsKey( extension ) )
					Game.Resources.RegisterPath( path );

				if ( type.IsUncompiled && type.TargetType != typeof( ScriptResource )
					&& (options.IncludeExtension is null || options.IncludeExtension( System.IO.Path.GetExtension( path ) )) )
				{
					sourceFiles.Add( (type, path) );
				}
			}

			foreach ( var (type, path) in sourceFiles.OrderBy( file => file.Path, StringComparer.OrdinalIgnoreCase ) )
			{
				remaining.Add( (mount.FileSystem, type, path) );
			}
		}

		foreach ( var (fileSystem, type, path) in remaining )
		{
			options.Token.ThrowIfCancellationRequested();
			LoadUncompiledResource( type, path, fileSystem, options.ReloadExisting );
		}

		return types;
	}

	/// <summary>
	/// Runs a resource's deferred PostLoad, in a profile scope labelled with its type.
	/// </summary>
	private static void PostLoad( GameResource resource )
	{
		using var scope = PostLoadOneScope.Start( resource.GetType().Name );
		resource.PostLoadInternal();
	}

	/// <summary>
	/// The compiled resources of some mounts, to load in order on the main thread. A reader thread reads their files
	/// a little ahead of it. One reader, because parallel reads contend and come out slower.
	/// </summary>
	private sealed class CompiledResources : IDisposable
	{
		const int ReadAhead = 64;

		public readonly record struct Entry( BaseFileSystem FileSystem, string Title, AssetTypeAttribute Type, string File );

		/// <summary>
		/// What was read for an entry, or why it couldn't be read.
		/// </summary>
		readonly record struct FileRead( Entry Entry, ResourceSystem.CompiledFile Compiled, Exception Error );

		readonly List<Entry> _entries = [];
		readonly bool _reloadExisting;
		readonly Package _sourcePackage;
		readonly BlockingCollection<FileRead> _reads = new( ReadAhead );
		readonly CancellationTokenSource _stopReading = new();

		public CompiledResources( IReadOnlyList<EnumeratedMount> mounts, Dictionary<string, AssetTypeAttribute> types, LoadOptions options )
		{
			_reloadExisting = options.ReloadExisting;
			_sourcePackage = options.SourcePackage;
			var typesByExtension = types.GetAlternateLookup<ReadOnlySpan<char>>();

			foreach ( var (fileSystem, title, files) in mounts )
			{
				foreach ( var file in files )
				{
					options.Token.ThrowIfCancellationRequested();
					if ( !typesByExtension.TryGetValue( System.IO.Path.GetExtension( file.AsSpan() ), out var type ) ) continue;
					if ( type.IsUncompiled ) continue;
					if ( options.IncludeExtension is not null && !options.IncludeExtension( System.IO.Path.GetExtension( file ) ) ) continue;
					if ( ShouldSkip( file ) ) continue;

					_entries.Add( new Entry( fileSystem, title, type, file ) );
				}
			}

			if ( _entries.Count > 0 )
				Task.Factory.StartNew( ReadAll, TaskCreationOptions.LongRunning );
		}

		public int Count => _entries.Count;

		public Entry this[int index] => _entries[index];

		/// <summary>
		/// Loads the next resource in order, deferring its PostLoad. Null if it's already loaded or failed.
		/// </summary>
		public GameResource LoadNext()
		{
			var read = TakeRead();
			var entry = read.Entry;

			// A file in an earlier mount can have loaded the same path
			if ( ShouldSkip( entry.File ) )
				return null;

			try
			{
				// A read off the main thread can collide with a main-thread write. Read it again here.
				if ( read.Error is not null )
					return Game.Resources.LoadGameResource( entry.Type, entry.File, entry.FileSystem, true, _sourcePackage, knownToExist: true );

				return Game.Resources.LoadGameResourceFromData( entry.Type, entry.File, read.Compiled, true, _sourcePackage );
			}
			catch ( Exception ex )
			{
				Log.Warning( ex, $"Exception when trying to load {entry.File}" );
				return null;
			}
		}

		/// <summary>
		/// Waits for the reader without a sync context, which would run the main thread's queued work mid-load.
		/// </summary>
		FileRead TakeRead()
		{
			if ( _reads.TryTake( out var read ) )
				return read;

			using var noContext = Sandbox.Tasks.SyncContext.Scope( null );
			return _reads.Take();
		}

		/// <summary>
		/// Whether to skip a file because it's already fully loaded, so this can run once per package without redundant
		/// work. Never when reloading.
		/// </summary>
		bool ShouldSkip( string file ) => !_reloadExisting && ResourceLibrary.TryGet<GameResource>( file.Trim( '/' ), out var existing ) && !existing.IsPromise;

		/// <summary>
		/// Stops the reader thread if loading stopped early.
		/// </summary>
		public void Dispose() => _stopReading.Cancel();

		void ReadAll()
		{
			try
			{
				foreach ( var entry in _entries )
					_reads.Add( Read( entry ), _stopReading.Token );

				_reads.CompleteAdding();
			}
			catch ( OperationCanceledException )
			{
			}
		}

		static FileRead Read( Entry entry )
		{
			try
			{
				return new FileRead( entry, ResourceSystem.ReadCompiled( entry.FileSystem, entry.File ), null );
			}
			catch ( Exception ex )
			{
				return new FileRead( entry, default, ex );
			}
		}
	}

	/// <summary>
	/// Awaits worker work without counting the wait against the main thread's slice of the frame. If it resumes in a later
	/// frame, that frame's slice starts fresh; in the same frame, the slice picks up where it left off. A task that's
	/// already done doesn't restart anything.
	/// </summary>
	internal static async Task<T> AwaitOutsideSlice<T>( Task<T> task, Stopwatch frameTime )
	{
		if ( task.IsCompleted )
			return await task;

		var frame = Application.FrameCount;
		frameTime.Stop();
		try
		{
			return await task;
		}
		finally
		{
			if ( Application.FrameCount != frame ) frameTime.Restart();
			else frameTime.Start();
		}
	}

	/// <summary>
	/// The main-thread slice for a load that resumed on a new engine frame behind a game's loading screen: the frame-rate
	/// cap's period less <see cref="LoadingFrameHeadroomMs"/>, between <see cref="DefaultSliceMs"/> and
	/// <see cref="MaxLoadingSliceMs"/>. <see cref="DefaultSliceMs"/> otherwise, and when uncapped.
	/// </summary>
	internal static long SliceBudgetMs( bool loadingScreenFrame, double framesPerSecond )
	{
		if ( !loadingScreenFrame || !(framesPerSecond > 0) || double.IsInfinity( framesPerSecond ) )
			return DefaultSliceMs;

		return (long)Math.Clamp( 1000.0 / framesPerSecond - LoadingFrameHeadroomMs, DefaultSliceMs, MaxLoadingSliceMs );
	}

	/// <summary>A slice everywhere but behind a capped loading screen: the editor, headless, background loads, pumps.</summary>
	internal const long DefaultSliceMs = 8;

	/// <summary>What a capped loading-screen frame keeps for everything but loading: input, the loading screen's UI, submission.</summary>
	internal const double LoadingFrameHeadroomMs = 4;

	/// <summary>The longest loading-screen slice, so a low cap (30 Hz) still updates the screen about every frame.</summary>
	internal const long MaxLoadingSliceMs = 24;

	/// <summary>
	/// Whether this frame belongs to a game's loading screen: not the editor or headless, not the menu's own background loads.
	/// </summary>
	static bool IsLoadingScreenFrame() => LoadingScreen.IsVisible && !Application.IsEditor && !Application.IsHeadless
		&& GlobalContext.Current != GlobalContext.Menu;

	/// <summary>
	/// Splits a loop across frames. Each frame's part gets its own profile scope and <see cref="DefaultSliceMs"/>, or a
	/// slice sized to the frame cap behind a loading screen (<see cref="SliceBudgetMs"/>).
	/// </summary>
	private sealed class FrameSlices : IDisposable
	{
		readonly ProfileScope _scope;
		readonly Stopwatch _frameTime;
		ulong _token;
		long _budgetMs = DefaultSliceMs;

		public FrameSlices( ProfileScope scope, Stopwatch frameTime )
		{
			_scope = scope;
			_frameTime = frameTime;
			_token = scope.BeginToken();
		}

		/// <summary>
		/// Whether this frame's part has had its time.
		/// </summary>
		public bool FrameIsUsed => _frameTime.ElapsedMilliseconds > _budgetMs;

		/// <summary>
		/// Ends this frame's part, shows <paramref name="subtitle"/> on the loading screen and waits for the next frame.
		/// </summary>
		public async Task NextFrame( string subtitle )
		{
			EndScope();
			LoadingScreen.Subtitle = subtitle;

			// A yield resumes in the queue pass that's running, and a frame runs several passes. Keep yielding until the next frame.
			// Code pumping the queue outside the engine loop never advances the frame, so give up after 8 passes.
			// Headless draws nothing, so one yield does.
			var context = SynchronizationContext.Current as Sandbox.Tasks.ExpirableSynchronizationContext;
			var frame = Application.FrameCount;
			var pass = context?.Frame ?? 0;
			do await Task.Yield();
			while ( !Application.IsHeadless && context is not null && SynchronizationContext.Current == context && Application.FrameCount == frame && context.Frame - pass < 8 );

			// Only a part that starts a real engine frame gets a longer slice: a queue pumped outside the loop keeps 8ms.
			_budgetMs = Application.FrameCount != frame && IsLoadingScreenFrame()
				? SliceBudgetMs( true, EngineLoop.FrameRateLimit.FramesPerSecond )
				: DefaultSliceMs;

			_frameTime.Restart();
			_token = _scope.BeginToken();
		}

		/// <summary>
		/// Ends the current frame's part. Safe to call twice.
		/// </summary>
		public void Dispose() => EndScope();

		void EndScope()
		{
			ProfileScope.End( _token );
			_token = 0;
		}
	}

	/// <summary>
	/// Reads uncompiled resource source, isolating I/O failures before a script batch is prepared.
	/// </summary>
	private static Resource LoadUncompiledResource( AssetTypeAttribute type, string path, BaseFileSystem fileSystem, bool reloadExisting )
	{
		try
		{
			return Game.Resources.LoadUncompiledResource( type, path, fileSystem,
				reloadExisting || type.TargetType == typeof( ScriptResource ) );
		}
		catch ( Exception exception )
		{
			Log.Warning( exception, $"Exception when trying to load {path}" );
			return null;
		}
	}

	/// <summary>
	/// Keeps script context failures from stopping unrelated resource loading. Empty scans do not create a scripting context.
	/// </summary>
	private static void PublishScriptResources( IReadOnlyDictionary<string, string> scripts, IReadOnlyCollection<string> removed,
		ScriptSystem.PreparedScriptFiles prepared, Dictionary<string, Stack<string>> shadowedSources = null )
	{
		if ( scripts.Count == 0 && removed.Count == 0 )
		{
			return;
		}
		try
		{
			Game.Scripting.LoadResourceFiles( scripts, removed, prepared, shadowedSources );
		}
		catch ( Exception exception )
		{
			Log.Warning( exception, "Exception when publishing script resources" );
		}
	}

	// Watchers belong to the mounted filesystem, not just the asset type. Game and menu contexts
	// can have different mounts, and a disposed mount must not prevent a new context from watching.
	static readonly System.Runtime.CompilerServices.ConditionalWeakTable<BaseFileSystem, Dictionary<(GlobalContext Context, string Type), WatcherSubscription>> Watchers = new();

	static void AddWatcherForType( AssetTypeAttribute type )
	{
		if ( string.IsNullOrEmpty( type.Extension ) )
			return;

		// Watcher already set up for this type - no need to allocate another one.
		var context = GlobalContext.Current;
		if ( context == GlobalContext.Menu && type.TargetType == typeof( ScriptResource ) )
			return;

		var fileSystem = EngineFileSystem.Mounted;
		var watchers = Watchers.GetOrCreateValue( fileSystem );
		var key = (context, type.TargetType.AssemblyQualifiedName);
		if ( watchers.ContainsKey( key ) )
			return;

		var watcher = fileSystem.Watch( $"*{type.RuntimeExtension}" );
		watcher.OnChanges += watch =>
		{
			if ( context.FileMount != fileSystem || context.ResourceSystem is null )
				return;

			// Watchers are dispatched together, outside the context in which they were created.
			using var scope = new GlobalContext.GlobalContextScope( context );
			OnAssetFilesChanged( watch, type );
		};

		var subscription = new WatcherSubscription( watcher );
		watchers[key] = subscription;
		subscription.CancellationRegistration = context.CancellationTokenSource.Token.Register( () =>
		{
			watcher.Dispose();
			watchers.Remove( key );
		} );
	}

	private static void OnAssetFilesChanged( FileWatch watch, AssetTypeAttribute type )
	{
		if ( type.TargetType == typeof( ScriptResource )
			&& (GlobalContext.Current == GlobalContext.Menu || GlobalContext.Current.ReceivesNetworkScripts) )
		{
			return;
		}

		var fs = EngineFileSystem.Mounted;
		if ( type.IsUncompiled )
		{
			var scripts = new Dictionary<string, string>( StringComparer.Ordinal );
			var removed = new List<string>();
			foreach ( var path in watch.Changes.Select( path => path.NormalizeFilename() ).Distinct( StringComparer.OrdinalIgnoreCase )
				.OrderBy( path => path, StringComparer.OrdinalIgnoreCase ) )
			{
				if ( fs.FileExists( path ) )
				{
					if ( LoadUncompiledResource( type, path, fs, reloadExisting: true ) is ScriptResource script )
					{
						scripts[script.ResourcePath] = script.Source;
					}
				}
				else if ( type.TargetType == typeof( ScriptResource ) )
				{
					removed.Add( Resource.FixPath( path ) );
				}
			}
			PublishScriptResources( scripts, removed, prepared: null );
			return;
		}

		Dictionary<string, (GameResource resource, ulong id)> removes = new();

		foreach ( var f in watch.Changes )
		{
			string path = Resource.FixPath( f );
			if ( !path.EndsWith( "_c" ) )
				path += "_c";

			// Added?
			if ( !ResourceLibrary.TryGet<GameResource>( path, out var resource ) || resource.IsPromise )
			{
				if ( !fs.FileExists( path ) )
					continue; // but doesn't exist? wtf

				Log.Info( $"Detected Added File {path}" );
				Game.Resources.LoadGameResource( type, path, fs );
				continue;
			}

			// Removed?
			if ( !fs.FileExists( path ) )
			{
				// but defer until later incase it's actually just been moved
				removes.TryAdd( path, (resource, resource.ResourceIdLong) );
				continue;
			}

			// Modified
			Span<byte> data = fs.ReadAllBytes( path );
			if ( data.Length <= 3 )
			{
				Log.Warning( $"Couldn't load json data from {path}" );
				continue;
			}

			// check what part of the resource was modified - compiled or source - do events
			bool isModifiedCompiled = resource.TryLoadFromData( data );
			bool isModifiedSource = false;
			if ( isModifiedCompiled && fs.FileExists( resource.ResourcePath ) )
			{
				var jsonBlob = fs.ReadAllText( resource.ResourcePath );
				if ( string.IsNullOrEmpty( jsonBlob ) ) continue;

				var sourceHash = jsonBlob.FastHash();
				if ( sourceHash != resource.LastSavedSourceHash && resource.LastSavedSourceHash != 0 )
				{
					IToolsDll.Current?.RunEvent<ResourceLibrary.IEventListener>( i => i.OnExternalChanges( resource ) );
					isModifiedSource = true;
				}
			}

			resource.PostReloadInternal();

			if ( isModifiedSource )
			{
				IToolsDll.Current?.RunEvent<ResourceLibrary.IEventListener>( i => i.OnExternalChangesPostLoad( resource ) );
			}
		}

		foreach ( (string path, (GameResource resource, ulong id)) in removes )
		{
			if ( id != resource.ResourceIdLong )
				continue; // id has been reassigned - this is a move, not a delete

			Log.Info( $"Detected Asset File Deleted {path}" );
			resource.DestroyInternal();
		}
	}

	internal static void Clear()
	{
		// Dispose of watchers too
		foreach ( var (_, watchers) in Watchers )
		{
			foreach ( var watcher in watchers.Values )
			{
				watcher.Dispose();
			}
			watchers.Clear();
		}
		Watchers.Clear();
	}

	/// <summary>
	/// Releases the cancellation callback as well as the watcher when cleared before context shutdown.
	/// </summary>
	private sealed class WatcherSubscription( FileWatch watcher ) : IDisposable
	{
		/// <summary>
		/// Context cancellation callback owned by this subscription.
		/// </summary>
		public CancellationTokenRegistration CancellationRegistration { get; set; }

		/// <inheritdoc />
		public void Dispose()
		{
			CancellationRegistration.Dispose();
			watcher.Dispose();
		}
	}
}
