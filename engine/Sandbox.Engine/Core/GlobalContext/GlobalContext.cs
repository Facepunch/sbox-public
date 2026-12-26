using Facepunch.ActionGraphs;
using Sandbox.Internal;
using Sandbox.Utility;
using System.Reflection;
using System.Text.Json;
using System.Threading;

namespace Sandbox.Engine;

internal partial class GlobalContext : Sandbox.UI.IUIContext
{
	/// <summary>
	/// Sandbox.GameInstance or Sandbox.Menu
	/// </summary>
	public Assembly LocalAssembly { get; set; }

	/// <summary>
	/// Queues reference migration through the package loader after the script types are registered.
	/// Returns a migration error if the queued swap was interrupted. An exception means queuing itself failed.
	/// </summary>
	internal Func<Assembly[], Assembly, Exception> ReplaceScriptAssembly { get; set; }

	/// <summary>
	/// Rebuilds existing script types before their C# dependencies migrate, without creating a scripting context.
	/// </summary>
	internal IDisposable PrepareScriptHotload( IReadOnlyList<Assembly> incoming, HotloadManager manager )
	{
		return scripting?.PrepareHotload( incoming, manager );
	}

	/// <summary>
	/// The input context for this game instance, which contains the current input state and bindings.
	/// </summary>
	public InputContext InputContext { get; set; }

	/// <summary>
	/// The active scene for this game instance.
	/// </summary>
	public Scene ActiveScene { get; set; }

	/// <summary>
	/// For the resource library
	/// </summary>
	public ResourceSystem ResourceSystem { get; set; }

	/// <summary>The reusable model preview studio, created only when this context renders a thumbnail.</summary>
	internal ModelThumbnailRenderer ModelThumbnails { get; set; }

	TypeLibrary _typeLibrary;

	/// <summary>
	/// Holds a list of available classes and types in the game, used for serialization and reflection.
	/// </summary>
	public TypeLibrary TypeLibrary
	{
		get
		{
			Bootstrap.AssertTypeLibraryReady();
			if ( _disabledReason is not null )
			{
				throw new InvalidOperationException( $"{nameof( TypeLibrary )} is currently inaccessible. Reason: {_disabledReason}" );
			}

			return _typeLibrary;
		}
		set
		{
			if ( _typeLibrary == value ) return;
			DisposeScripting();
			_typeLibrary = value;
		}
	}

	private ScriptSystem scripting;
	internal ScriptSystem ExistingScripting => scripting;

	/// <summary>
	/// Network clients use the host's script set, even when local packages contain script source.
	/// </summary>
	internal bool ReceivesNetworkScripts => scripting?.ReceivesNetworkFiles == true
		|| (this == Game && Networking.IsClient);

	/// <summary>
	/// Resumes ready scripts in this context's scene scope without creating an unused scripting system.
	/// </summary>
	internal void TickScripting() => scripting?.Tick();

	internal ScriptSystem Scripting
	{
		get
		{
			if ( Application.IsStandalonePanelBuild ) throw new NotSupportedException( "Standalone panel builds do not support scene scripting." );
			_ = TypeLibrary;
			return scripting ??= new ScriptSystem( this );
		}
	}

	private void DisposeScripting()
	{
		if ( Application.IsStandalonePanelBuild ) return;
		scripting?.Dispose();
		scripting = null;
	}

	NodeLibrary nodeLibrary;
	readonly List<(System.Reflection.Assembly Assembly, bool LogErrors)> pendingNodeAssemblies = new();
	bool flushingNodeAssemblies;

	/// <summary>
	/// For actiongraph. Assemblies queued with <see cref="AddNodeAssemblyLater"/> are added the first time it's read.
	/// </summary>
	public NodeLibrary NodeLibrary
	{
		get
		{
			if ( pendingNodeAssemblies.Count > 0 ) FlushPendingNodeAssemblies();
			return nodeLibrary;
		}
		set
		{
			lock ( pendingNodeAssemblies ) pendingNodeAssemblies.Clear();
			nodeLibrary = value;
		}
	}

	internal bool HasNodeLibrary => nodeLibrary is not null;

	internal void ResetNodeLibrary()
	{
		lock ( pendingNodeAssemblies ) pendingNodeAssemblies.Clear();
		nodeLibrary.Reset();
	}

	/// <summary>
	/// Adding an assembly to the node library is slow, and only matters once action graphs are read or written.
	/// </summary>
	internal void AddNodeAssemblyLater( System.Reflection.Assembly assembly, bool logErrors = true )
	{
		lock ( pendingNodeAssemblies ) pendingNodeAssemblies.Add( (assembly, logErrors) );
	}

	/// <summary>
	/// Take an assembly out of the node library without adding everything still queued first, which is what reading
	/// <see cref="NodeLibrary"/> would do: a game closed before anything read its action graphs added them all on the way out.
	/// </summary>
	internal void RemoveNodeAssembly( System.Reflection.Assembly assembly )
	{
		lock ( pendingNodeAssemblies ) pendingNodeAssemblies.RemoveAll( x => x.Assembly == assembly );
		nodeLibrary?.RemoveAssembly( assembly );
	}

	void FlushPendingNodeAssemblies()
	{
		lock ( pendingNodeAssemblies )
		{
			if ( flushingNodeAssemblies ) return;
			flushingNodeAssemblies = true;

			try
			{
				foreach ( var (assembly, logErrors) in pendingNodeAssemblies.ToArray() )
				{
					var result = nodeLibrary.AddAssembly( assembly );
					if ( !logErrors ) continue;

					foreach ( var error in result.Errors )
					{
						Log.Error( $"{error.Key}: {error.Value}" );
					}
				}

				pendingNodeAssemblies.Clear();
			}
			finally
			{
				flushingNodeAssemblies = false;
			}
		}
	}

	/// <summary>
	/// All of the mounted assets
	/// </summary>
	public BaseFileSystem FileMount { get; set; }

	/// <summary>
	/// A persistent data folder for the current package.
	/// </summary>
	public BaseFileSystem FileData { get; set; }

	/// <summary>
	/// Allows a common place for an org's data
	/// </summary>
	public BaseFileSystem FileOrg { get; set; }

	/// <summary>
	/// Special options for serializing json
	/// </summary>
	public JsonSerializerOptions JsonSerializerOptions { get; set; }

	/// <summary>
	/// For running tasks in a kind of sandboxed way
	/// </summary>
	public TaskSource TaskSource { get; set; }

	/// <summary>
	/// Creates tokens that will be cancelled at the end of the game
	/// </summary>
	public CancellationTokenSource CancellationTokenSource { get; set; }

	/// <summary>
	/// The event system isn't used that much anymore, we should move away from it.
	/// </summary>
	public EventSystem EventSystem { get; set; }

	/// <summary>
	/// The UI system for the game, which manages the user interface elements and their interactions.
	/// </summary>
	public UISystem UISystem { get; set; }

	/// <summary>
	/// Holds cookies for the game, which can be used for storing session data or other small pieces of information that need to persist across requests.
	/// </summary>
	public CookieContainer Cookies { get; set; }

	/// <summary>
	/// Holds language data for the game.
	/// </summary>
	public LanguageContainer Language { get; set; }

	/// <summary>
	/// Runtime override for <see cref="Platform.Chat.ShowUI"/>, scoped to this game session.
	/// </summary>
	internal bool? ChatShowUIOverride { get; set; }

	/// <summary>
	/// Per-context lookup of loaded surfaces by physics index and name hash.
	/// Kept here so Menu and Game contexts each maintain their own set, preventing
	/// game-session teardown from clearing surfaces owned by the persistent menu context.
	/// </summary>
	internal Dictionary<int, Sandbox.Surface> Surfaces { get; } = new();
	internal Dictionary<uint, Sandbox.Surface> SurfacesByNameHash { get; } = new();

	internal void ClearSurfaces()
	{
		Surfaces.Clear();
		SurfacesByNameHash.Clear();
	}

	/// <summary>
	/// The global context for the game, which holds references to various systems and libraries used throughout the game.
	/// </summary>
	public GlobalContext()
	{
		CancellationTokenSource = new CancellationTokenSource();
		ResourceSystem = new ResourceSystem();
		EventSystem = new EventSystem();
	}

	/// <summary>
	/// Should be called before using. This will re-initialize the task source stuff, ready to use.
	/// </summary>
	public void Reset()
	{
		ModelThumbnails?.Dispose();
		ModelThumbnails = null;
		DisposeScripting();
		var oldCts = CancellationTokenSource;

		try
		{
			oldCts?.Cancel();
		}
		catch ( Exception e )
		{
			Log.Warning( e, "Exception in cancellation callback during context reset" );
		}

		oldCts?.Dispose();
		CancellationTokenSource = new CancellationTokenSource();

		// Frame waits of the tasks just cancelled end now, not when a scene next ticks (which keeps their game alive till then)
		Sandbox.Tasks.SyncContext.FrameStage.ReleaseCancelled();

		ActiveScene = null;

		TaskSource = new TaskSource( 1 );

		EventSystem?.Dispose();
		EventSystem = new EventSystem();

		UISystem?.Clear();

		Cookies?.Dispose();
		Cookies = null;

		ResourceSystem?.Clear();
		ResourceSystem = new ResourceSystem();

		ClearSurfaces();
		ChatShowUIOverride = null;
	}

	/// <summary>
	/// Called once at process shutdown. Clears and nulls all held references
	/// without re-allocating — use <see cref="Reset"/> for the between-game teardown.
	/// </summary>
	public void Shutdown()
	{
		ModelThumbnails?.Dispose();
		ModelThumbnails = null;
		DisposeScripting();
		CancellationTokenSource?.Cancel();
		CancellationTokenSource?.Dispose();
		CancellationTokenSource = null;

		UISystem?.Clear();
		UISystem = null;

		InputContext = null;

		ResourceSystem?.Clear();
		ResourceSystem = null;

		ClearSurfaces();
		ChatShowUIOverride = null;

		EventSystem?.Dispose();
		EventSystem = null;

		Cookies?.Dispose();
		Cookies = null;

		ActiveScene = null;
	}

	string _disabledReason;

	/// <summary>
	/// We sometimes want to disable access to certain things, like when we're running static initializers.
	/// This prevents users from relying on behaviours that are not stable.
	/// </summary>
	public IDisposable DisableTypelibraryScope( string reason )
	{
		var oldReason = _disabledReason;
		_disabledReason = reason;

		return new DisposeAction( () => _disabledReason = oldReason );
	}

	internal void OnHotload()
	{
		scripting?.InvalidateBindings();
		ReflectionQueryCache.ClearTypeCache();

		if ( !Application.IsUnitTest )
			VertexLayout.FreeAll();

		// These systems might be null in unit tests

		ResourceSystem?.OnHotload();
		UISystem?.OnHotload();
	}
}
