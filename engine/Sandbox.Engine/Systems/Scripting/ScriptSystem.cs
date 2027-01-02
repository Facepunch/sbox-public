using Sandbox.Engine;

namespace Sandbox;

/// <summary>
/// Executes source chunks and commands in the current game state. Loaded definitions are shared,
/// while each execution has private locals. Identical source can share compiled code without sharing execution state.
/// Async functions resume during the owning game tick. Await their tasks instead of blocking the engine thread.
/// Scripting is unavailable in the menu.
/// </summary>
[Expose]
public sealed partial class ScriptSystem
{
	private const int CacheCapacity = 256;
	private readonly GlobalContext _context;
	private readonly int _threadId = Environment.CurrentManagedThreadId;
	private readonly Breen.ScriptSystem _runtime;
	// The resolver rebuilds its indexes on demand. Migrating them would walk the entire outgoing catalog.
	[SkipHotload]
	private readonly TypeLibraryScriptResolver _resolver;
	private readonly Dictionary<string, LinkedListNode<Breen.ScriptDocument>> _commandDocuments = new( StringComparer.Ordinal );
	private readonly LinkedList<Breen.ScriptDocument> _recentDocuments = new();
	private bool _disposed;
	private bool _restoreOnTick;
	private int _depth;
	private Breen.ScriptModule Module { get; set; }

	/// <summary>
	/// Runtime values shared by all scripts in this game context.
	/// </summary>
	public ScriptStore Globals { get; }

	/// <summary>
	/// The most recent source compilation, publication or startup failure, or null after a successful load.
	/// </summary>
	public Script.ScriptError LastError => _fileLoadError ?? _fileStartupErrors.Values.FirstOrDefault() ?? Module.LastError?.ToEngineError();

	/// <summary>
	/// Whether publication was interrupted. The next game tick tries to restore the last accepted files.
	/// This remains readable when execution is blocked, as do the retained diagnostics.
	/// </summary>
	public bool RequiresReload
	{
		get
		{
			CheckContextAccess();
			return Module.IsFaulted;
		}
	}

	/// <summary>
	/// Structural dependencies still missing from the current state and retained load/startup failures.
	/// Named-file startup failures remain until that file is changed or removed. Reading diagnostics never
	/// retries execution and remains possible after a publication fault in the owning context.
	/// </summary>
	public IReadOnlyList<Script.ScriptError> Diagnostics
	{
		get
		{
			CheckContextAccess();
			return Module.Diagnostics.Select( diagnostic => diagnostic.ToEngineError() )
				.Concat( _fileStartupErrors.Values )
				.Concat( _fileLoadError is null ? [] : new[] { _fileLoadError } ).Distinct().ToArray();
		}
	}

	/// <summary>
	/// Creates an independent store. Share it between scripts belonging to the same owner.
	/// </summary>
	public ScriptStore CreateStore()
	{
		CheckAccess();
		return new( this );
	}

	internal ScriptSystem( GlobalContext context )
	{
		if ( context == GlobalContext.Menu )
		{
			throw new InvalidOperationException( "Scripting is unavailable in the menu." );
		}

		_context = context;
		_resolver = new( context.TypeLibrary );
		_runtime = new( new()
		{
			Resolver = _resolver,
			RequireListedEnumFields = ScriptFrameworkApi.RequiresListedEnumFields,
			DefaultNamespaces = ["Sandbox"],
			CacheCapacity = CacheCapacity,
			GlobalStaticTypes = [typeof( Internal.GlobalGameNamespace )],
			PrimitiveMemberFilter = member => !TypeLibraryScriptResolver.IsDenied( member ),
			ExtensionTypes =
			[
				typeof( SandboxSystemExtensions ),
				typeof( Enumerable ),
				typeof( MathX ),
				typeof( SandboxGameExtensions ),
				typeof( System.Collections.Generic.CollectionExtensions ),
				typeof( MemoryExtensions ),
				typeof( System.Net.Http.Json.HttpContentJsonExtensions ),
				typeof( System.Text.Json.JsonSerializer ),
			]
		} );
		Globals = new( this );
		_runtime.SetStore( "global", Globals.Instance );
		Module = CreateModule();
	}

	private Breen.ScriptModule CreateModule()
	{
		var module = new Breen.ScriptModule( _runtime, CheckAccess, assemblyOptions: new()
		{
			Name = "Sandbox.Game.Scripts",
			Wrappers = ScriptNetworkWrappers.Instance,
			ReuseUnchangedAssembly = true,
			AllowAdditionalAssemblies = true,
			SourceLocationAttribute = SourceLocationConstructor,
			XmlSummaryAttribute = DescriptionConstructor,
			FieldInitializerAttribute = typeof( Upgraders.InitializedByAttribute ).GetConstructor( [typeof( string )] ),
			AssemblyChanged = ReplaceAssembly,
			TypesAdded = AddTypes
		} );
		module.ValidatingUpdate += ValidateUpdate;
		return module;
	}

	private void RecoverFaultedModule()
	{
		if ( !Module.IsFaulted ) return;

		Module.Dispose();
		Module = CreateModule();
		// Keep the authored sources and global store. The fresh module needs every named file compiled again.
		_restoreNamedFiles = true;
		_fileStartupErrors.Clear();
	}

	/// <summary>
	/// Executes source in the current state. Matching functions and whole types are replaced; omitted definitions remain.
	/// Each call has fresh private locals. The optional filename is used for diagnostics and source navigation.
	/// Contexts owning named files, including scanned script resources, must use LoadFiles for edits or CreateScript for temporary commands.
	/// Clients receiving the host's scripts must use temporary commands instead of publishing local declarations.
	/// </summary>
	/// <param name="source">The source chunk to compile and execute.</param>
	/// <param name="filePath">An optional diagnostic filename; it does not own declarations.</param>
	/// <returns>True on success; otherwise <see cref="LastError"/> describes the failure.</returns>
	public bool Load( string source, string filePath = "" )
	{
		CheckSourceAccess();
		ArgumentNullException.ThrowIfNull( source );
		if ( _namedFiles.Count > 0 )
		{
			throw new InvalidOperationException( "This context owns named script files. Use LoadFiles for updates or CreateScript for temporary commands." );
		}
		_fileLoadError = null;
		RecoverFaultedModule();
		Module.SetStartupStore( "local", new() );
		var result = Module.Execute( source, filePath );
		_restoreOnTick = Module.IsFaulted;
		if ( !Module.IsFaulted && result.Success && Module.Assembly is null )
		{
			UnregisterAssembly();
		}
		return result.Success;
	}

	/// <summary>
	/// Runs a script using cached code and returns its value.
	/// Throws if execution fails, no value is returned, or the return type is incompatible with <typeparamref name="T"/>.
	/// </summary>
	/// <typeparam name="T">The exact value type or compatible reference type of the returned value.</typeparam>
	public T Run<T>( string source )
	{
		Enter();
		try
		{
			return Module.Run<T>( source );
		}
		catch ( Breen.ScriptException exception )
		{
			throw new Script.ScriptException( exception.Code, exception.Message, exception.InnerException );
		}
		finally
		{
			Exit();
		}
	}

	/// <summary>
	/// Creates a reusable script. Syntax and execution errors are reported through <see cref="Script.LastError"/>.
	/// Scripts with the same source share a cached document. The first run compiles code for its input types.
	/// Supply a local store to share persistent fields or preserve them across source edits.
	/// If omitted, the script receives its own local store.
	/// </summary>
	public Script CreateScript( string source, ScriptStore locals = null )
	{
		CheckAccess();
		ArgumentNullException.ThrowIfNull( source );
		locals?.CheckAccess( this );
		var instance = Module.CreateCommand( GetCommandDocument( source ) );
		instance.SetStore( "local", (locals ?? CreateStore()).Instance );
		return new Script( this, instance );
	}

	private Breen.ScriptDocument GetCommandDocument( string source )
	{
		// Breen caches compiled code by document identity. Each command still owns its arguments and locals.
		if ( _commandDocuments.TryGetValue( source, out var node ) )
		{
			_recentDocuments.Remove( node );
			_recentDocuments.AddFirst( node );
			return node.Value;
		}

		var document = Breen.ScriptDocument.Parse( source );
		_commandDocuments.Add( source, _recentDocuments.AddFirst( document ) );
		if ( _commandDocuments.Count > CacheCapacity )
		{
			_commandDocuments.Remove( _recentDocuments.Last.Value.Source );
			_recentDocuments.RemoveLast();
		}

		return document;
	}

	/// <summary>
	/// Analyzes source for editor display without running scripts, getters or host methods.
	/// Inputs describe types, not values. Call on the owning context's thread. The returned
	/// snapshot can be queried independently; recreate it after source, inputs or permissions change.
	/// </summary>
	public Script.Analysis Analyze( string source, IEnumerable<Script.Input> inputs = null )
		=> Analyze( source, inputs, null );

	internal Script.Analysis Analyze( string source, IEnumerable<Script.Input> inputs, Type receiverType )
	{
		CheckAccess();
		ArgumentNullException.ThrowIfNull( source );
		var metadata = inputs?.Select( input => input.ToBreenInput() );
		if ( receiverType is not null )
		{
			var supplied = metadata?.ToArray() ?? [];
			var receiver = new ScriptReceiverSource( source, supplied.Select( input => input.Name ) );
			if ( receiver.HasReceiver )
			{
				metadata = supplied.Append( new Breen.EditorInput( receiver.InputName, receiverType ) );
				return new Script.Analysis( Module.AnalyzeEditor( Breen.ScriptDocument.Parse( receiver.Compiled ), metadata ), receiver );
			}
			metadata = supplied;
		}
		return new Script.Analysis( Module.AnalyzeEditor( Breen.ScriptDocument.Parse( source ), metadata ) );
	}

	internal void CheckAccess()
	{
		CheckContextAccess();
		if ( Module.IsFaulted ) throw new InvalidOperationException( "Script publication was interrupted. Reload the source to rebuild the script module." );
	}

	private void CheckContextAccess()
	{
		CheckThread();
		if ( _disposed ) throw new InvalidOperationException( "This scripting context has ended." );
		if ( GlobalContext.Current != _context ) throw new InvalidOperationException( "Scripts must be used in their owning game context." );
		// Honor contexts where access is temporarily disabled, such as static initialization.
		_ = _context.TypeLibrary;
	}

	internal void CheckThread()
	{
		if ( Environment.CurrentManagedThreadId != _threadId ) throw new InvalidOperationException( "Scripts must be used on their owning thread." );
	}

	internal void InvalidateBindings()
	{
		_resolver.ClearTypeNames();
		if ( _publishingAssembly )
		{
			Module.InvalidateAssemblyBindings();
		}
		else
		{
			_runtime.InvalidateBindings();
		}

		// Breen refreshes the module's file and declaration scopes lazily. Refresh them now
		// so an idle module can release old package types without running another script.
		Module.ValidateDeclarations();
	}

	internal void Enter()
	{
		CheckAccess();
		if ( _depth >= 32 ) throw new InvalidOperationException( "The script invocation depth limit was exceeded." );
		_depth++;
	}

	internal void Exit() => _depth--;

	/// <summary>
	/// Resumes a bounded batch of async script continuations on the owning context's thread each frame.
	/// </summary>
	internal void Tick()
	{
		if ( _disposed ) return;
		if ( _restoreOnTick )
		{
			// A host callback interrupted publication. Restore the last accepted files once.
			// If the host is still failing, the next source edit can try again.
			_restoreOnTick = false;
			var error = LastError;
			var restored = ApplyFiles( _namedFiles, null );
			if ( !restored.Success )
			{
				Log.Warning( $"Couldn't restore scripts after hotload: {LastError}" );
				return;
			}
			_fileLoadError = error;
		}

		if ( Module.IsFaulted ) return;
		CheckAccess();
		_runtime.PumpAsync( maxContinuations: 100 );
	}

	internal void Dispose()
	{
		if ( _disposed )
		{
			return;
		}
		DetachNetworkFiles();
		Module.Dispose();
		UnregisterAssembly();
		_libraries.Clear();
		_commandDocuments.Clear();
		_recentDocuments.Clear();
		_disposed = true;
		_runtime.ClearCaches();
	}
}
