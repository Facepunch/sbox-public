using Sandbox.Engine;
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
	}

	// Native resource extensions (with _c suffix) not covered by AssetTypeAttribute.
	private static readonly HashSet<string> NativeExtensions = new( StringComparer.OrdinalIgnoreCase )
	{
		".vmat_c", ".vmdl_c", ".vtex_c", ".shader_c", ".vanmgrph_c", ".ag_c", ".anim_c", ".skel_c"
	};

	/// Registers resource paths into PathIndex without loading them, for any file whose
	/// extension is in <paramref name="extensions"/>. Called during LoadAllGameResource.
	private static void RegisterPaths( ReadOnlySpan<string> files, HashSet<string> extensions )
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

	private static Dictionary<string, AssetTypeAttribute> GetAssetTypes()
	{
		return GlobalContext.Current.TypeLibrary.GetAttributes<AssetTypeAttribute>().DistinctBy( x => x.Extension )
			.ToDictionary( x => x.RuntimeExtension, x => x, StringComparer.OrdinalIgnoreCase );
	}

	internal static void LoadAllGameResource( BaseFileSystem fileSystem, bool reloadExisting = false, Package sourcePackage = null )
	{
		var sw = Stopwatch.StartNew();
		var types = GetAssetTypes();

		var allFiles = fileSystem.FindFile( "/", "*", true ).ToArray();

		// Union GameResource extensions with native-only ones so PathIndex covers everything.
		var allExtensions = new HashSet<string>( types.Keys, StringComparer.OrdinalIgnoreCase );
		allExtensions.UnionWith( NativeExtensions );

		RegisterPaths( allFiles, allExtensions );
		types = LoadUncompiledResources( [new EnumeratedMount( fileSystem, null, allFiles )], types, new() { ReloadExisting = reloadExisting } );

		var allResources = new List<GameResource>();
		var typesByExtension = types.GetAlternateLookup<ReadOnlySpan<char>>();

		foreach ( var file in allFiles )
		{
			if ( !typesByExtension.TryGetValue( System.IO.Path.GetExtension( file.AsSpan() ), out var type ) )
				continue;
			if ( type.IsUncompiled )
				continue;

			// Skip resources that are already fully loaded - this allows calling this method
			// multiple times (e.g. once per package) without redundant work.
			if ( !reloadExisting && ResourceLibrary.TryGet<GameResource>( file.Trim( '/' ), out var existing ) && !existing.IsPromise )
				continue;

			try
			{
				var se = Game.Resources.LoadGameResource( type, file, fileSystem, true, sourcePackage, knownToExist: true );
				if ( se != null ) allResources.Add( se );
			}
			catch ( Exception ex )
			{
				Log.Warning( ex, $"Exception when trying to load {file}" );
			}
		}

		//
		// When we're loading a bunch of GameResource we defer their PostLoad until everything is loaded.
		// Everyone is gonna wanna do Resource.Get<>() within their PostLoad and not care about load order.
		// This keeps things intuitive for end users.
		//
		foreach ( var resource in allResources )
		{
			resource.PostLoadInternal();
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
		var reloadExisting = options.ReloadExisting;
		var includeExtension = options.IncludeExtension;
		var sw = Stopwatch.StartNew();
		var types = GetAssetTypes();

		var allExtensions = new HashSet<string>( types.Keys, StringComparer.OrdinalIgnoreCase );
		allExtensions.UnionWith( NativeExtensions );
		var extensionLookup = allExtensions.GetAlternateLookup<ReadOnlySpan<char>>();

		var mountFiles = new List<EnumeratedMount>( mounts.Count );
		int totalFiles = 0;

		for ( int m = 0; m < mounts.Count; m++ )
		{
			var mount = mounts[m];
			if ( mount.Title is not null )
			{
				LoadingScreen.Title = $"Loading {mount.Title}";
			}

			var files = new List<string>();
			var enumeratedFiles = mounts.Count == 1 && options.PreEnumeratedFiles is { } preEnumerated
				? await preEnumerated
				: mount.FileSystem.FindFile( "/", "*", true );
			foreach ( var file in enumeratedFiles )
			{
				ct.ThrowIfCancellationRequested();
				files.Add( file );
				if ( extensionLookup.Contains( System.IO.Path.GetExtension( file.AsSpan() ) ) )
					Game.Resources.RegisterPath( file );
				if ( sw.ElapsedMilliseconds > 8 ) { LoadingScreen.Subtitle = System.IO.Path.GetFileName( file ); await Task.Yield(); sw.Restart(); }
			}

			totalFiles += files.Count;
			mountFiles.Add( new EnumeratedMount( mount.FileSystem, mount.Title, files ) );
		}

		ScriptSystem.PreparedScriptFiles preparedScripts = null;
		if ( options.ScriptPreparation is { } preparationTask && GlobalContext.Current != GlobalContext.Menu && !GlobalContext.Current.ReceivesNetworkScripts )
		{
			try
			{
				preparedScripts = await preparationTask.WaitAsync( ct );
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
			sw.Restart();
		}

		types = LoadUncompiledResources( mountFiles, types, options, preparedScripts );

		var allResources = new List<GameResource>();
		var typesByExtension = types.GetAlternateLookup<ReadOnlySpan<char>>();
		int processedFiles = 0;

		for ( int m = 0; m < mountFiles.Count; m++ )
		{
			var (fileSystem, title, files) = mountFiles[m];
			if ( title is not null )
			{
				LoadingScreen.Title = $"Loading {title}";
			}

			for ( int i = 0; i < files.Count; i++ )
			{
				var file = files[i];
				ct.ThrowIfCancellationRequested();
				if ( totalFiles > 0 )
				{
					LoadProgress.Report( (double)processedFiles++ / totalFiles );
				}
				if ( !typesByExtension.TryGetValue( System.IO.Path.GetExtension( file.AsSpan() ), out var type ) ) continue;
				if ( type.IsUncompiled ) continue;
				if ( includeExtension is not null && !includeExtension( System.IO.Path.GetExtension( file ) ) ) continue;

				// Skip resources that are already fully loaded - this allows calling this method
				// multiple times (e.g. once per package) without redundant work.
				if ( !reloadExisting && ResourceLibrary.TryGet<GameResource>( file.Trim( '/' ), out var existing ) && !existing.IsPromise )
					continue;

				try
				{
					var se = Game.Resources.LoadGameResource( type, file, fileSystem, true, options.SourcePackage, knownToExist: true );
					if ( se != null ) allResources.Add( se );
				}
				catch ( Exception ex )
				{
					Log.Warning( ex, $"Exception when trying to load {file}" );
				}

				if ( sw.ElapsedMilliseconds > 8 ) { LoadingScreen.Subtitle = System.IO.Path.GetFileName( file ); await Task.Yield(); sw.Restart(); }
			}
		}

		foreach ( var resource in allResources )
		{
			ct.ThrowIfCancellationRequested();
			resource.PostLoadInternal();
			if ( sw.ElapsedMilliseconds > 8 ) { LoadingScreen.Subtitle = System.IO.Path.GetFileName( resource.ResourcePath ); await Task.Yield(); sw.Restart(); }
		}

		LoadingScreen.Subtitle = null;

		foreach ( var type in types )
			AddWatcherForType( type.Value );
	}

	/// <summary>
	/// Loads source assets before compiled resources, allowing their declarations to participate in deserialization.
	/// Scripts across all mounts publish together in one batch and execute in path order before other source assets;
	/// ordinary resource loads only read their source.
	/// </summary>
	private static Dictionary<string, AssetTypeAttribute> LoadUncompiledResources( IReadOnlyList<EnumeratedMount> mounts,
		Dictionary<string, AssetTypeAttribute> types, LoadOptions options, ScriptSystem.PreparedScriptFiles awaitedPreparation = null )
	{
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
			PublishScriptResources( scripts, removed: [], awaitedPreparation, shadowedSources );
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
				if ( resource.IsExternalSourceChange( sourceHash ) )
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

	/// <summary>
	/// Load a resource's compiled file now if it was written after the resource was loaded, like when the editor
	/// recompiles an outdated asset while registering it on startup. The file watchers would only load it a few
	/// frames later, once the editor may have used the old version. A source changed outside of the editor is left
	/// to them, since they report it as an external change.
	/// </summary>
	internal static bool LoadIfRecompiled( GameResource resource, string compiledFile, string sourceFile )
	{
		if ( resource is null || resource.IsPromise || resource.LastLoadedTime == default || resource.HasUnsavedChanges )
			return false;

		if ( string.IsNullOrEmpty( compiledFile ) || string.IsNullOrEmpty( sourceFile ) )
			return false;

		try
		{
			if ( System.IO.File.GetLastWriteTimeUtc( compiledFile ) <= resource.LastLoadedTime || !System.IO.File.Exists( sourceFile ) )
				return false;

			if ( resource.IsExternalSourceChange( System.IO.File.ReadAllText( sourceFile ).FastHash() ) )
				return false;

			if ( !resource.TryLoadFromData( System.IO.File.ReadAllBytes( compiledFile ) ) )
				return false;

			resource.PostReloadInternal();
			return true;
		}
		catch ( Exception ex )
		{
			Log.Warning( ex, $"Exception when trying to load {compiledFile}" );
			return false;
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
