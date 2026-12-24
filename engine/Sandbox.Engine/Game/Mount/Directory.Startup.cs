using Sandbox.Engine;
using System.IO;
using System.Reflection;
using System.Threading;

namespace Sandbox.Mounting;

//
// The shipped mount DLLs under mounts/ load in the background at startup. Workers read each DLL, load it, warm its
// reflection data and construct and Initialize its mounts. The main thread then registers one folder per engine frame,
// in folder order: type library enrollment, publishing the mounts, static constructors and, once MountFromConfig has
// run, mounting the enabled ones. Asset and thumbnail search paths are added up front, in the same order.
//
// Nothing waits for this at startup. Callers that need a mount which may not have registered yet use GetAsync or
// WaitForSourcesAsync, which share a one-folder-per-frame registration budget. Synchronous
// resource loads on the main thread commit the rest there and then (GetForSynchronousUse).
//
public static partial class Directory
{
	// Worker: PrepareFolder. Main thread: CommitFolder, containing LoadAssembly (and the type library enrollment scopes)
	// per assembly; WaitForSources where a caller makes the main thread wait for the workers
	static readonly ProfileScope prepareFolderScope = new( "Mounting.Directory.PrepareFolder" );
	static readonly ProfileScope commitFolderScope = new( "Mounting.Directory.CommitFolder" );
	static readonly ProfileScope waitForSourcesScope = new( "Mounting.Directory.WaitForSources" );

	/// <summary>
	/// A folder under mounts/ with DLLs in it.
	/// </summary>
	sealed record MountFolder( string Name, string FullPath, LocalFileSystem FileSystem, string[] Dlls );

	/// <summary>
	/// A loaded mount assembly and its initialized, unregistered mounts.
	/// </summary>
	sealed record PreparedAssembly( string Path, string Ident, Assembly Assembly, BaseGameMount[] Mounts );

	sealed record PreparedFolder( MountHost Host, List<PreparedAssembly> Assemblies );

	static StagedLoader<MountFolder, PreparedFolder> _startup;

	/// <summary>
	/// True once every shipped mount assembly found at startup has registered, or failed to, or startup was cancelled.
	/// </summary>
	internal static bool SourcesReady => _startup?.IsReady ?? true;

	/// <summary>
	/// Completes when <see cref="SourcesReady"/> is. Only engine frames, <see cref="WaitForSourcesAsync"/> or
	/// <see cref="DrainSources"/> move it on: don't block the main thread on it.
	/// </summary>
	internal static Task WhenSourcesReady => _startup?.WhenReady ?? Task.CompletedTask;

	static void BeginStartup( List<MountFolder> folders )
	{
		var host = _system;

		// Projects open now, by ident. A DLL for one of them isn't loaded; checked again on the main thread before registering
		var openProjects = (Project.All ?? [])
			.Select( x => $"{x.Config.Org}.{x.Config.Ident}" )
			.ToHashSet( StringComparer.OrdinalIgnoreCase );

		startupPacer = default;
		_startup = new StagedLoader<MountFolder, PreparedFolder>(
			folders,
			( folder, token ) => PrepareFolder( host, folder, openProjects, token ),
			CommitFolder,
			( folder, e ) => Log.Warning( e, $"Exception when loading mount folder: {folder.FullPath}" ),
			maxParallel: Math.Max( 2, Environment.ProcessorCount / 2 ),
			discard: prepared => Discard( prepared.Assemblies ) );
	}

	/// <summary>
	/// Worker: everything about a folder that doesn't touch shared engine state.
	/// </summary>
	static PreparedFolder PrepareFolder( MountHost host, MountFolder folder, HashSet<string> openProjects, CancellationToken token )
	{
		using var timing = prepareFolderScope.Start( folder.Name );

		var assemblies = new List<PreparedAssembly>();

		foreach ( var dllPath in folder.Dlls )
		{
			if ( token.IsCancellationRequested )
			{
				// Never handed to the loader, so nothing else drops these
				Discard( assemblies );
				token.ThrowIfCancellationRequested();
			}

			try
			{
				byte[] bytes = File.ReadAllBytes( dllPath );

				// Only the AssemblyMetadata attributes: decoding the others resolves framework assemblies for every mount
				var metadata = AssemblyMetadata.GetMetadataValues( bytes )
					.ToDictionary( a => a.Key, a => a.Value );

				if ( metadata.TryGetValue( "Ident", out var ident ) == false || IsOpenProject( ident, openProjects ) )
				{
					// this is an already open project, don't load it twice
					continue;
				}

				// Trusted, like every assembly a local project ships precompiled (ActivePackage.IsUncheckedAssembly):
				// these come with the game install, built by SboxBuild build-mount
				var assembly = Assembly.Load( bytes );

				// Fill the runtime's reflection caches here rather than in the type library enrollment on the main thread
				var mountTypes = MountHost.GetMountTypes( assembly );

				// BaseGameMount.Initialize is documented to run in parallel with other mounts. A cancelled one is skipped
				var mounts = mountTypes
					.Select( x => token.IsCancellationRequested ? null : host.Create( x, folder.FileSystem ) )
					.Where( x => x is not null )
					.ToArray();

				assemblies.Add( new PreparedAssembly( dllPath, ident, assembly, mounts ) );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Exception when loading mount assembly: {dllPath}" );
			}
		}

		return new PreparedFolder( host, assemblies );
	}

	static bool IsOpenProject( string ident, HashSet<string> openProjects )
	{
		return Package.TryParseIdentParts( ident, out var parsed ) && openProjects.Contains( $"{parsed.org}.{parsed.package}" );
	}

	/// <summary>
	/// Main thread: register what a worker prepared.
	/// </summary>
	static void CommitFolder( MountFolder folder, PreparedFolder prepared )
	{
		ThreadSafe.AssertIsMainThread();
		using var timing = commitFolderScope.Start( folder.Name );

		// LoadSources ran again and replaced the host these were made for
		if ( prepared.Host != _system )
		{
			Discard( prepared.Assemblies );
			return;
		}

		// Registering adds to the menu and game type libraries, which may still be building on a worker this early
		Bootstrap.WaitForPreparedTypeLibraries();

		var registered = new List<BaseGameMount>();

		foreach ( var assembly in prepared.Assemblies )
		{
			try
			{
				CommitAssembly( assembly );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Exception when loading mount assembly: {assembly.Path}" );
			}

			// Including those whose static constructors then threw, which stay registered as they always have
			registered.AddRange( assembly.Mounts.Where( x => Get( x.Ident ) == x ) );
		}

		MountLateFromConfig( registered );
	}

	/// <summary>
	/// What <see cref="LoadAssembly"/> does for an assembly loaded and initialized on a worker.
	/// </summary>
	static void CommitAssembly( PreparedAssembly prepared )
	{
		var assembly = prepared.Assembly;
		using var timing = loadAssemblyScope.Start( assembly.GetName().Name );

		// A project with this ident opened while it loaded
		if ( Project.FindByIdent( prepared.Ident ) is not null )
		{
			Discard( prepared.Mounts );
			return;
		}

		try
		{
			// Keep every provider visible in settings. An uninstalled provider has no
			// resources to deserialize until a game requests its component types.
			if ( !Application.IsEditor && !Application.IsUnitTest && !Application.IsHeadless
				&& !Application.IsDedicatedServer && prepared.Mounts.Length > 0 && !prepared.Mounts.Any( x => x.IsInstalled ) )
				DeferTypeAssembly( assembly );
			else
				AddTypeAssembly( assembly );
		}
		catch ( System.Exception e )
		{
			Log.Warning( e, $"Couldn't add the types of mount assembly {assembly.GetName().Name} to the type library, not loading it" );
			Discard( prepared.Mounts );
			return;
		}

		try
		{
			_system.PublishAll( prepared.Mounts );
		}
		catch
		{
			// Don't keep the types of a mount that failed to register, nor the mounts it didn't get to
			RemoveAssembly( assembly );
			Discard( prepared.Mounts.Where( x => Get( x.Ident ) != x ) );
			throw;
		}

		ReflectionUtility.RunAllStaticConstructors( assembly );
	}

	static readonly List<Assembly> deferredTypes = new();

	internal static void DeferTypeAssembly( Assembly assembly )
	{
		lock ( _typeAssemblies )
		{
			if ( !_typeAssemblies.Contains( assembly ) && !deferredTypes.Contains( assembly ) )
				deferredTypes.Add( assembly );
		}
	}

	// Game packages can use a provider's components even without a local installation.
	// Finish registration before loading any package, sharing the work over loading frames.
	internal static async Task PrepareGameTypesAsync( CancellationToken token = default )
	{
		await WaitForSourcesAsync();
		Assembly[] pending;
		lock ( _typeAssemblies ) pending = deferredTypes.ToArray();

		// Each addition invalidates the library's attribute cache. Scan the whole
		// library for JSON upgraders just once, including after a cancelled load.
		bool changed = false;
		try
		{
			foreach ( var assembly in pending )
			{
				token.ThrowIfCancellationRequested();
				if ( !HasDeferredTypes( assembly ) ) continue;

				try
				{
					changed |= RegisterTypes( assembly, registerConsoleMembers: true );
				}
				catch ( Exception e )
				{
					Log.Warning( e, $"Couldn't register mount assembly {assembly.GetName().Name}" );
					RemoveAssembly( assembly );
				}

				await Task.Yield();
			}
		}
		finally
		{
			if ( changed ) UpdateUpgraders();
		}
	}

	static void Discard( IEnumerable<PreparedAssembly> assemblies )
	{
		foreach ( var assembly in assemblies )
		{
			Discard( assembly.Mounts );
		}
	}

	static void Discard( IEnumerable<BaseGameMount> mounts )
	{
		foreach ( var mount in mounts )
		{
			mount.Unregister();
		}
	}

	/// <summary>
	/// Called every engine frame: registers at most one prepared mount folder once the startup splash has gone, and then
	/// only on a frame after one with room to spare (<see cref="BackgroundStartupPacer"/>), so registration neither holds
	/// up the first usable menu frame nor piles onto the busy ones after it. Anything that needs a mount sooner asks for it
	/// (<see cref="WaitForSourcesAsync"/>, <see cref="DrainSources"/>).
	/// </summary>
	internal static void TickStartup()
	{
		if ( _startup is not { IsReady: false } startup ) return;
		if ( !StartupReadiness.Revealed ) return;
		if ( !startupPacer.Next() ) return;

		startup.CommitNext( Application.FrameCount );
	}

	static BackgroundStartupPacer startupPacer;

	/// <summary>
	/// Main thread: register every shipped mount now, waiting for the workers still preparing them. They never wait on
	/// the main thread, so this can't deadlock. Does nothing off the main thread, or from inside a registration.
	/// </summary>
	internal static void DrainSources()
	{
		if ( _startup is not { IsReady: false } startup ) return;
		if ( !ThreadSafe.IsMainThread ) return;

		using var wait = waitForSourcesScope.Start();
		startup.CommitAll();
	}

	/// <summary>
	/// Wait until every shipped mount found at startup has registered. Registration shares a one-folder-per-frame budget
	/// with TickStartup. Before the frame loop starts, explicit requests advance through the startup task pump instead.
	/// Worker callers switch to the main thread without blocking it on preparation. Cancellation releases every waiter.
	/// </summary>
	internal static async Task WaitForSourcesAsync()
	{
		while ( _startup is { IsReady: false } startup )
		{
			// Asked from inside a registration, such as a mount's static constructor: the rest can't register until it
			// returns, so waiting here could never end. It has what has registered so far, its own mounts included
			if ( startup.IsCommitting && ThreadSafe.IsMainThread ) return;

			if ( !ThreadSafe.IsMainThread )
			{
				await MainThread.Wait();
				continue;
			}

			if ( EngineLoop.LoopFrames == 0 )
			{
				// Bootstrap can pump async work before it can run a frame.
				if ( startup.CommitNext() ) await Task.Yield();
				else await Task.WhenAny( startup.NextPrepared, startup.WhenReady );
				continue;
			}

			startup.CommitNext( Application.FrameCount );
			if ( startup.IsReady ) return;

			await Task.WhenAny( FrameStartWaiters.Next(), startup.WhenReady );
		}
	}

	/// <summary>
	/// <see cref="Get"/>, waiting for the shipped mounts to register if there's no such mount yet.
	/// </summary>
	internal static async Task<BaseGameMount> GetAsync( string ident )
	{
		var source = Get( ident );
		if ( source is not null || SourcesReady ) return source;

		var startup = _startup;
		await startup.WhenPrepared;
		if ( startup == _startup && !startup.ContainsPrepared( folder => folder.Assemblies.Any( assembly => assembly.Mounts.Any( mount => mount.Ident == ident ) ) ) )
			return Get( ident );

		await WaitForSourcesAsync();
		return Get( ident );
	}

	/// <summary>
	/// <see cref="Get"/> for a synchronous resource lookup, which can't wait: on the main thread an unknown mount
	/// registers the shipped mounts there and then. Elsewhere it's only what has registered so far.
	/// </summary>
	static BaseGameMount GetForSynchronousUse( string ident )
	{
		var source = Get( ident );
		if ( source is not null || SourcesReady ) return source;

		DrainSources();
		return Get( ident );
	}

	static void CancelStartup()
	{
		lock ( _typeAssemblies ) deferredTypes.Clear();
		var startup = _startup;
		_startup = null;

		if ( startup is null || startup.IsReady && startup.WhenPrepared.IsCompleted ) return;

		startup.Cancel( Timeout.InfiniteTimeSpan );
	}

	/// <summary>
	/// Stop loading mounts in the background, before the Steam API they initialize with goes away. Waiters carry on.
	/// Initialization and disposal of unpublished mounts must finish before native services are torn down.
	/// </summary>
	internal static void Shutdown()
	{
		CancelStartup();
		SteamIntegration.Close();
	}
}
