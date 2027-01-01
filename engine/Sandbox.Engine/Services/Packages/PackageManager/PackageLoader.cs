using Sandbox.Audio;
using Sandbox.Engine;
using Sandbox.Internal;
using Sentry;
using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace Sandbox;

/// <summary>
/// Handles the loading of package assemblies into a loadcontext.
/// </summary>
internal sealed partial class PackageLoader : IDisposable
{
	bool FastHotloadEnabled => HotloadManager.hotload_fast;

	private List<LoadedAssembly> Loaded { get; set; } = new();
	private LoadContext LoadContext { get; set; }
	private ILHotload ILHotload { get; set; }
	internal HotloadManager HotloadManager { get; private set; }
	private bool retryPackageMigration;
	private Assembly[] retainedScriptAssemblies;
	private List<LoadedAssembly> IncomingThisHotload { get; } = new();

	/// <summary>
	/// In tools mode we don't register events unless they're from a tools project
	/// </summary>
	public bool ToolsMode { get; set; }

	public bool MenuMode { get; set; }


	Logger log { get; } = new Logger( "PackageLoader" );
	HashSet<PackageManager.ActivePackage> loadedPackages = new();
	HashSet<(PackageManager.ActivePackage ap, string filename)> changedPackageDlls = new();

	/// <summary>
	/// Called on Game Loop Init
	/// </summary>
	public PackageLoader( string name, Assembly parentAssembly )
	{
		log = new Logger( $"PackageLoader/{name}" );
		LoadContext = new LoadContext( parentAssembly );
		// ILHotload only makes sense for the editor
		if ( Application.IsEditor || Application.IsUnitTest )
		{
			ILHotload = new ILHotload( name );
		}
		HotloadManager = new HotloadManager( name );
		HotloadManager.OnSuccess += OnHotloadSuccess;
		HotloadManager.AssemblyResolver = PackageManager.AssemblyResolver;

		loadedPackages.Clear();
		changedPackageDlls.Clear();
	}

	internal void QueueCompiledAssemblies( IReadOnlyList<CompilerOutput> outputs )
	{
		foreach ( var output in outputs )
		{
			var package = loadedPackages.FirstOrDefault( x => x.Package is LocalPackage local
				&& (local.Compiler == output.Compiler || local.EditorCompiler == output.Compiler) );
			if ( package is null )
				continue;

			changedPackageDlls.Add( (package, $"/.bin/{output.Compiler.AssemblyName}.dll") );
		}
	}

	public void Dispose()
	{
		foreach ( var dllWatcher in dllWatchers )
		{
			dllWatcher.Dispose();
		}
		dllWatchers.Clear();

		OnAfterHotload = null;
		retryPackageMigration = false;
		retainedScriptAssemblies = null;

		Loaded.Clear();
		Loaded = null;

		LoadContext.UnloadChildren();
		LoadContext.Unload();
		LoadContext = null;

		// The runtime's cache of reflected generic instantiations would keep the contexts alive
		ReflectionUtility.ForgetCollectibleMethodInstantiations();

		// So would System.Text.Json's metadata for the game's types, cached in the engine's serializer options
		ReflectionUtility.ForgetSerializerTypes();

		// And the runtime's timers, for the games' plain delays still waiting
		Tasks.ClosedGameDelays.Drop();

		ILHotload?.Dispose();
		ILHotload = null;

		HotloadManager.Dispose();
		HotloadManager = null;
	}



	private bool LoadPendingChanges()
	{
		log.Trace( "Loading Pending Changes" );

		var allChangedDlls = this.changedPackageDlls.ToArray();
		this.changedPackageDlls.Clear();

		if ( !allChangedDlls.Any() )
			return false;

		// Entries without a package come from a stream (e.g. assemblies sent by a server)
		// and were already swapped in by AddAssembly when they arrived.
		loadedPackages.RemoveWhere( x => x.FileSystem is null );
		var changedPackageDlls = allChangedDlls
										.Where( x => x.ap?.FileSystem is not null )
										.ToArray();

		var changedPackages = new HashSet<PackageManager.ActivePackage>();

		//
		// We need to force-reload any package assemblies that depend on a changed package.
		//

		var hotloadedPackages = new HashSet<PackageManager.ActivePackage>();

		//
		// Resolve stream-swapped assemblies back to their loaded package, so packages that
		// depend on them (e.g. targeted addons referencing their parent game) reload below.
		//
		foreach ( var e in allChangedDlls.Where( x => x.ap is null ) )
		{
			// only full swaps matter - a fast hotload keeps the same assembly instance
			if ( !IncomingThisHotload.Any( x => e.filename.Equals( x.Name, StringComparison.OrdinalIgnoreCase ) ) )
				continue;

			var owner = FindLoadedPackageForAssembly( e.filename );
			if ( owner is not null )
			{
				hotloadedPackages.Add( owner );
			}
		}

		// Package order alone can load an assembly before one it references. Loaded first, it resolves that assembly by
		// name to the previous version and keeps those stale types. Ordering the whole batch by assembly references
		// fixes that; package order is kept wherever assemblies don't depend on each other.
		var batch = new List<(PackageManager.ActivePackage ap, string filename)>();
		var orderer = new AssemblyOrderer();
		var hasNewAssemblies = false;

		foreach ( var e in Package.SortByReferences( changedPackageDlls, x => x.ap.Package ) )
		{
			// don't load editor dlls here unless we're in tools mode
			if ( e.filename.EndsWith( ".editor.dll", StringComparison.OrdinalIgnoreCase ) && !ToolsMode )
				continue;

			orderer.Add( batch.Count.ToString(), e.ap.AssemblyFileSystem.ReadAllBytes( e.filename ).ToArray() );
			batch.Add( e );
		}

		foreach ( var (index, bytes) in orderer.GetDependencyOrdered() )
		{
			var e = batch[int.Parse( index )];

			var result = LoadAssemblyFromPackage( e.ap, e.filename, bytes, skipUnchanged: true );
			if ( result is not null )
				changedPackages.Add( e.ap );

			if ( result is { IsFirstVersion: true } )
				hasNewAssemblies = true;

			if ( result is not null && !result.FastHotload )
			{
				hotloadedPackages.Add( e.ap );
			}
		}

		var toolBaseHotloaded = hotloadedPackages.Any( x => x.Package.IsNamed( "local.toolbase" ) );

		bool ReferencesHotloadedPackage( Package package )
		{
			if ( package.TypeName == "tool" && toolBaseHotloaded )
				return true;

			return package.EnumeratePackageReferences()
				.Any( x => hotloadedPackages
					.Any( y => y.Package.IsNamed( x ) ) );
		}

		var dependentPackages = loadedPackages
			.Where( x => !changedPackages.Contains( x ) && !hotloadedPackages.Contains( x ) )
			.Where( x => ReferencesHotloadedPackage( x.Package ) )
			.ToArray();

		foreach ( var package in Package.SortByReferences( dependentPackages, x => x.Package ) )
		{
			if ( LoadAllAssembliesFromPackage( package ) )
				hasNewAssemblies = true;
		}

		return hasNewAssemblies;
	}

	/// <summary>
	/// Find the loaded package an assembly belongs to, given its name (without extension).
	/// Used for assemblies that arrived without a package, e.g. streamed from a server.
	/// </summary>
	private PackageManager.ActivePackage FindLoadedPackageForAssembly( string assemblyName )
	{
		var owner = loadedPackages.FirstOrDefault( x => x.AssemblyFileSystem?.FileExists( $"{assemblyName}.dll" ) == true );
		if ( owner is not null )
			return owner;

		// Package assemblies are named "package.{org}.{ident}" - fall back to matching by ident,
		// for packages whose assemblies don't exist on disk (e.g. compiled from a code archive).
		if ( assemblyName.StartsWith( "package.", StringComparison.OrdinalIgnoreCase ) )
		{
			var ident = assemblyName["package.".Length..];
			return loadedPackages.FirstOrDefault( x => x.Package.IsNamed( ident ) );
		}

		return null;
	}

	private bool LoadAssemblyFromStream( string assmName, Stream stream, out LoadedAssembly assembly )
	{
		assembly = null;

		byte[] bytes;
		using ( var ms = new System.IO.MemoryStream() )
		{
			stream.CopyTo( ms );
			bytes = ms.ToArray();
		}

		try
		{
			assembly = AddAssembly( null, assmName, bytes, null );
		}
		catch ( Exception e )
		{
			log.Warning( e, $"Couldn't load streamed assembly '{assmName}'" );
			return false;
		}
		changedPackageDlls.Add( (null, assmName) );

		return assembly is not null;
	}

	private LoadedAssembly LoadAssemblyFromPackage( PackageManager.ActivePackage ap, string filename, byte[] bytes = null, bool skipUnchanged = false )
	{
		log.Trace( $"Loading \"{filename}\" from {ap.Package.Title}" );

		// is this a compiler created from the Editor folder in a game addon?
		bool isEditorAssembly = filename.EndsWith( ".editor.dll", StringComparison.OrdinalIgnoreCase ) && !ap.Package.IsRemote;
		bool isToolAssembly = ap.Package.TypeName == "tool" || isEditorAssembly;
		var assmName = System.IO.Path.GetFileNameWithoutExtension( filename );

		// if this is an editor dll, it shouldn't have loaded anywhere but the tools!
		Assert.False( isToolAssembly && !ToolsMode );
		Assert.True( ap.AssemblyFileSystem.FileExists( filename ), "File doesn't exist? Maybe a case sensitivity issue??" );

		bytes ??= ap.AssemblyFileSystem.ReadAllBytes( filename ).ToArray();
		if ( skipUnchanged )
		{
			var loaded = Loaded.FirstOrDefault( x => string.Equals( x.Name, assmName, StringComparison.OrdinalIgnoreCase ) );
			if ( loaded?.CompiledAssemblyBytes is { } previous && bytes.AsSpan().SequenceEqual( previous ) )
				return null;
		}

		//
		// Report errors here to sentry with extra information
		//
		using var scope = SentrySdk.PushScope();

		if ( ap.Package is LocalPackage local && !Application.IsStandalone )
		{
			var compiler = isToolAssembly ? local.EditorCompiler : local.Compiler;

			SentrySdk.ConfigureScope( scope =>
			{
				scope.Contexts["Code Changes"] = compiler?.ChangeSummary;
			} );
		}

		//
		// Read the codearchive - so we can send this to the client
		//
		var codearchivefilename = System.IO.Path.ChangeExtension( filename, ".cll" );
		byte[] codeArchive = null;
		if ( ap.AssemblyFileSystem.FileExists( codearchivefilename ) )
		{
			codeArchive = ap.AssemblyFileSystem.ReadAllBytes( codearchivefilename ).ToArray();
		}

		var result = AddAssembly( ap.Package, assmName, bytes, codeArchive );

		if ( result.FastHotload && ap.Package is LocalPackage lp )
		{
			//
			// For local packages, tell the package's compiler that a fast hotload has occurred for this compiled version.
			// We do this so the compiler will roll back its MetadataReference to the last version that wasn't fast hotloaded.
			// Other compilers that reference this package's compiler should reference non-fast-hotloaded versions only.
			//

			Assert.NotNull( result.Version );

			if ( result.IsEditorAssembly )
			{
				lp.EditorCompiler?.NotifyFastHotload( result.Version );
			}
			else
			{
				lp.Compiler?.NotifyFastHotload( result.Version );
			}
		}

		return result;
	}

	private List<FileWatch> dllWatchers = new();

	private void LoadPackage( string ident, bool exactName = false )
	{
		log.Trace( $"LoadPackage( {ident} )" );
		var sw = Stopwatch.StartNew();

		var ap = PackageManager.Find( ident, exactName );
		if ( ap == null )
		{
			var packages = string.Join( " - \n", PackageManager.ActivePackages.Select( x => x.Package.FullIdent ) );

			throw new System.Exception( $"LoadPackage: Couldn't find active package '{ident}' ({exactName}:exactName)\n{packages}" );
		}

		// The menu and tool addons skip the access check, so only the loaders made for them take them
		if ( ap.Package is LocalPackage { IsBuiltIn: true } && !ToolsMode && !MenuMode )
		{
			log.Warning( $"LoadPackage: '{ident}' is a built-in addon, it doesn't load here" );
			return;
		}

		loadedPackages.RemoveWhere( x => x.FileSystem is null );
		if ( !loadedPackages.Add( ap ) )
			return;

		// if this is a local package, we can watch for dll changes
		if ( ap.Package is LocalPackage packageLocal )
		{
			var fw = ap.AssemblyFileSystem.Watch( "*.dll" );
			fw.OnChangedFile += dllName =>
			{
				// Outside the editor, a DLL that appears while a game runs was written by nothing we trust
				if ( !Application.IsEditor && Game.InGame )
					return;

				changedPackageDlls.Add( (ap, dllName) );
			};
			dllWatchers.Add( fw );

			//
			// Hack Sadface: If this is a local game then include the base as a dependency
			//
			{
				bool needsToolsPackage = packageLocal.TypeName == "tool";

				if ( needsToolsPackage )
				{
					LoadPackage( "local.toolbase" );
				}
			}
		}

		//
		// Load any referenced packages first
		//
		foreach ( var child in ap.Package.EnumeratePackageReferences() )
		{
			if ( PackageManager.Find( child ) == null )
			{
				log.Warning( $"LoadPackage: skipping missing dependency '{child}'" );
				continue;
			}

			LoadPackage( child );
		}

		try
		{
			LoadAllAssembliesFromPackage( ap );

			// Make sure we load the loose content as well
			FileSystem.Mounted.Mount( ap.FileSystem );
			System.Threading.Interlocked.Increment( ref PackageManager.MountGeneration );
		}
		catch
		{
			// Failed to load assemblies, remove as a loaded package
			// If Hack Sadface gets resolved this could be removed and loadedPackages.Add be moved here instead
			loadedPackages.Remove( ap );
			throw;
		}

		log.Trace( $"LoadPackage {ident} took {sw.Elapsed.TotalSeconds:0.00}s" );
	}

	private bool LoadAllAssembliesFromPackage( PackageManager.ActivePackage package )
	{
		ArgumentNullException.ThrowIfNull( package );

		// An assembly runs its static constructors as soon as it's added, so everything it references has to be
		// loaded first. The filesystem lists them alphabetically, which needn't be that order.
		var ordered = new AssemblyOrderer();

		foreach ( var assemblyName in package.AssemblyFileSystem.FindFile( "", "*.dll", true ) )
		{
			if ( assemblyName.EndsWith( ".editor.dll", StringComparison.OrdinalIgnoreCase ) && !ToolsMode )
				continue;

			ordered.Add( assemblyName, package.AssemblyFileSystem.ReadAllBytes( assemblyName ).ToArray() );
		}

		var hasNewAssemblies = false;
		foreach ( var (assemblyName, bytes) in ordered.GetDependencyOrdered() )
		{
			var result = LoadAssemblyFromPackage( package, assemblyName, bytes );

			if ( result?.Assembly == null )
				throw new System.Exception( $"Error loading {assemblyName}" );

			if ( result.IsFirstVersion )
				hasNewAssemblies = true;
		}

		return hasNewAssemblies;
	}

	LoadedAssembly AddAssembly( Package package, string assemblyName, byte[] dllBytes, byte[] codeArchive )
	{
		// A remote or streamed assembly picks its own name, it can't take the place of one the access check never ran on
		if ( package is not LocalPackage && PackageManager.ActivePackages.Any( x => PackageManager.ActivePackage.IsUncheckedLocalAssembly( x, assemblyName ) ) )
			throw new InvalidDataException( $"'{assemblyName}' from {package?.FullIdent ?? "the network"} has the name of a local assembly" );

		LoadedAssembly loaded = new LoadedAssembly();
		loaded.Name = assemblyName;
		loaded.Package = package;
		loaded.CodeArchiveBytes = codeArchive;
		loaded.CompiledAssemblyBytes = dllBytes;

		if ( dllBytes is not null )
		{
			// The runtime treats code from a sandboxed context as untrusted: everything but the local assemblies built without the access check
			var sandboxed = !PackageManager.ActivePackages.Any( x => x.Package == package && PackageManager.ActivePackage.IsUncheckedLocalAssembly( x, assemblyName ) );

			PackageManager.AssemblyResolver.AddAssembly( dllBytes, assemblyName );
			using ( ProfileScope.Open( "Package.LoadAssemblyImage" ) )
			{
				loaded.Assembly = LoadContext.LoadWithEmbeds( dllBytes, false, sandboxed );
			}
			PackageManager.AssemblyResolver.TrackLoadedImage( loaded.Assembly, dllBytes );
			loaded.Version = loaded.Assembly?.GetName().Version;
			loaded.Name = loaded.Assembly?.GetName().Name;
		}

		return AddAssembly( loaded );
	}

	internal LoadedAssembly AddAssembly( LoadedAssembly incoming )
	{
		var outgoing = Loaded.FirstOrDefault( x => incoming.Name == x.Name );

		log.Trace( $"AddAssembly {incoming.Assembly} [{incoming.Name}] (outgoing:{outgoing?.Assembly})" );

		//foreach( var l in Loaded )
		//{
		//	log.Trace( $" - '{l.Name}'" );
		//}

		//
		// Skip if it's already loaded
		//
		if ( incoming.Assembly == outgoing?.Assembly )
		{
			log.Trace( $" - Unchanged Assembly - skipping" );
			return outgoing;
		}

		if ( TryFastHotload( incoming, outgoing ) )
		{
			log.Trace( $" - Fast Hotloaded" );
			LoadContext?.UnloadChild( incoming!.Assembly );
			EmitFastHotloadEvent( incoming );
			return outgoing;
		}

		log.Trace( $" - Full Hotloaded" );

		if ( outgoing is not null )
		{
			Loaded.Remove( outgoing );
			log.Trace( $"	Unloading {outgoing}" );
			ILHotload?.RemoveDetours( outgoing.Assembly );
			LoadContext?.UnloadChild( outgoing.Assembly );
		}

		Loaded.Add( incoming );

		if ( incoming.Assembly is not null )
		{
			// We haven't added the incoming assembly to TypeLibrary yet, so we don't
			// let static constructors use it when calling RunAllStaticConstructors below.

			using var disableTypeLibrary = GlobalContext.Current.DisableTypelibraryScope( "Disabled during static constructors." );

			if ( !ToolsMode )
			{
				_ = ReflectionUtility.PreJITAsync( incoming.Assembly );
			}

			//
			// We can't let user code run during hotload, so run static constructors now.
			//

			try
			{
				using var statics = ProfileScope.Open( "Package.StaticConstructors" );
				ReflectionUtility.RunAllStaticConstructors( incoming.Assembly );
			}
			catch ( Exception ex )
			{
				Log.Warning( ex, $"{ex.GetType().Name} thrown while running static constructors for {incoming.Name}" );
				Log.Warning( ex );
			}
		}

		//
		// Replace( old, new ) will gracefully handle null for either old or new. We need to
		// call it in any case to tell hotload to check static fields in the new assembly during
		// hotloads, or stop checking fields in the old one.
		//

		using ( ProfileScope.Open( "Package.HotloadReplace" ) )
			HotloadManager.Replace( outgoing?.Assembly, incoming.Assembly );

		//
		// The switch event is only called when switching an assembly.
		// Not when adding. Or removing. This should be handled by the code that is
		// adding or removing.
		//
		if ( incoming.Assembly is not null && outgoing?.Assembly is not null )
		{
			incoming.FullHotload = true;
			TriggerUnregisterEvent( outgoing );
			IncomingThisHotload.Add( incoming );
		}

		return incoming;
	}

	/// <summary>
	/// If successful, will change outgoing in place and return true
	/// </summary>
	private bool TryFastHotload( LoadedAssembly incoming, LoadedAssembly outgoing )
	{
		if ( ILHotload is null ) return false;
		if ( incoming is null || outgoing is null ) return false;
		if ( !FastHotloadEnabled ) return false;
		if ( HasOldReferencedAssemblyUnloaded( incoming?.Assembly, outgoing?.Assembly ) ) return false;
		if ( !SameTrust( incoming.Assembly, outgoing.Assembly ) ) return false;

		var sw = Stopwatch.StartNew();

		if ( !ILHotload.Replace( outgoing?.Assembly, outgoing?.ModifiedAssembly ?? outgoing?.Assembly, incoming?.Assembly ) )
			return false;

		sw.Stop();

		log.Trace( $"Fast hotloaded {outgoing.Assembly} with methods from {incoming.Assembly} in {sw.ElapsedMilliseconds}ms" );

		// callbacks
		OnHotloadSuccess();

		//
		// garry: What do we do here? Which assembly changed? What do we need to store?
		//

		outgoing.FastHotload = true;
		outgoing.ModifiedAssembly = incoming?.Assembly;
		outgoing.CodeArchiveBytes = incoming.CodeArchiveBytes;
		outgoing.CompiledAssemblyBytes = incoming.CompiledAssemblyBytes;
		outgoing.Version = incoming.Assembly.GetName().Version;
		return true;
	}

	/// <summary>
	/// Whether both assemblies' contexts are sandboxed, or neither is. Fast hotload runs the incoming code as the outgoing
	/// assembly's, so it would run checked code as trusted, or the other way round, when a local project's access check was
	/// turned on or off between two compiles: those reload in full.
	/// </summary>
	internal static bool SameTrust( Assembly incoming, Assembly outgoing ) => IsSandboxed( incoming ) == IsSandboxed( outgoing );

	static bool IsSandboxed( Assembly assembly ) => assembly is not null
		&& System.Runtime.Loader.AssemblyLoadContext.GetLoadContext( assembly ) is { } context && SandboxedLoadContext.Is( context );

	/// <summary>
	/// Return true if, between <paramref name="incoming"/> and <paramref name="outgoing"/>,
	/// package references are added or removed, or a package reference changes version and wasn't fast-hotloaded itself.
	/// If either is the case, the incoming assembly can't be fast-hotloaded because the types it references have changed.
	/// </summary>
	private bool HasOldReferencedAssemblyUnloaded( Assembly incoming, Assembly outgoing )
	{
		foreach ( var asmRefName in incoming?.GetReferencedAssemblies() ?? Array.Empty<AssemblyName>() )
		{
			if ( !(asmRefName.Name?.StartsWith( "package.", StringComparison.OrdinalIgnoreCase ) ?? false) )
			{
				// Only care about package references
				continue;
			}

			var oldRefName = outgoing?.GetReferencedAssemblies()
				.FirstOrDefault( x => asmRefName.Name.Equals( x.Name, StringComparison.OrdinalIgnoreCase ) );

			if ( oldRefName == null )
			{
				// New reference
				return true;
			}

			if ( asmRefName.Version == null || oldRefName.Version == null )
			{
				log.Warning( "Unable to determine version of referenced package assembly" );
				return true;
			}

			if ( oldRefName.Version.CompareTo( asmRefName.Version ) == 0 )
			{
				// Referenced version hasn't changed
				continue;
			}

			var hotloadedAssembly = Loaded.FirstOrDefault( x => x.Name == asmRefName.Name && x.FastHotload );

			if ( hotloadedAssembly is not null && asmRefName.Version.Equals( hotloadedAssembly.Version ) )
			{
				// Referenced version was fast hotloaded, so old referenced version is still loaded,
				// so we can safely fast hotload
				continue;
			}

			log.Trace( $"Can't fast hotload, referenced assembly {asmRefName} has changed" );
			return true;
		}

		return false;
	}

	/// <summary>
	/// Trigger a switch event
	/// </summary>
	private void EmitFastHotloadEvent( LoadedAssembly incoming )
	{
		foreach ( var enroller in Enrollers.ToArray() )
		{
			try
			{
				enroller.OnHotloadEvent( incoming );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Error when running Enrollers fast hotload event for {enroller.Name}" );
			}
		}
	}

	/// <summary>
	/// Trigger a switch event
	/// </summary>
	private void TriggerRegisterEvent( LoadedAssembly incoming )
	{
		foreach ( var enroller in Enrollers.ToArray() )
		{
			try
			{
				enroller.OnRegisterEvent( incoming );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Error when running Enrollers register event for {enroller.Name}" );
			}
		}
	}

	/// <summary>
	/// Trigger a switch event
	/// </summary>
	private void TriggerUnregisterEvent( LoadedAssembly outgoing )
	{
		foreach ( var enroller in Enrollers.ToArray() )
		{
			try
			{
				enroller.OnUnregisterEvent( outgoing );
			}
			catch ( System.Exception e )
			{
				Log.Warning( e, $"Error when running Enrollers Unregister event for {enroller.Name}" );
			}
		}
	}

	/// <summary>
	/// Returns the loaded assemblies for a package and its dependencies.
	/// </summary>
	private LoadedAssembly[] GetLoadedAssemblies( string packageIdent )
	{
		HashSet<LoadedAssembly> foundList = new();
		CollectLoadedAssemblies( packageIdent, foundList, new HashSet<PackageManager.ActivePackage>() );
		return foundList.ToArray();
	}

	/// <summary>
	/// Adds a package's dependencies' assemblies, then its own. A package shared by several dependants is only walked once.
	/// </summary>
	private void CollectLoadedAssemblies( string packageIdent, HashSet<LoadedAssembly> foundList, HashSet<PackageManager.ActivePackage> visited )
	{
		var package = PackageManager.Find( packageIdent );
		if ( package is null || !visited.Add( package ) ) return;

		var assemblyList = package.AssemblyFileSystem.FindFile( "", "*.dll", true ).ToArray();

		foreach ( var child in package.Package.EnumeratePackageReferences() )
		{
			CollectLoadedAssemblies( child, foundList, visited );
		}

		foreach ( var assemblyName in assemblyList.OrderBy( x => x.Length ) )
		{
			var withoutExtension = System.IO.Path.GetFileNameWithoutExtension( assemblyName );
			var found = Loaded.FirstOrDefault( x => x.Name == withoutExtension );
			if ( found is not null )
			{
				foundList.Add( found );
			}
		}
	}

	public void HotloadWatch( Assembly assembly )
	{
		if ( assembly is null ) return;
		HotloadManager.Watch( assembly );
	}

	public void HotloadIgnore( Assembly assembly )
	{
		if ( assembly is null ) return;
		HotloadManager.Ignore( assembly );
	}

	/// <summary>
	/// While this says so, changed assemblies wait to load: code that runs across frames (a content build's managed
	/// compile in the editor) finishes with the code it started with.
	/// </summary>
	internal static Func<bool> HoldHotload { get; set; }

	/// <summary>
	/// Migrates an emitted script assembly using the same roots and completion callbacks as package hotload.
	/// A pending package replacement includes the script change in its next swap.
	/// </summary>
	/// <returns>The migration error if the replacement was queued but its reference walk was interrupted.</returns>
	internal Exception ReplaceScriptAssembly( Assembly[] previous, Assembly incoming )
	{
		if ( HotloadManager is null )
		{
			// Context teardown can follow disposal of its package loader.
			if ( incoming is null ) return null;
			throw new ObjectDisposedException( nameof( PackageLoader ) );
		}

		HotloadManager.ReplaceScriptAssemblies( previous, incoming );

		// If a package is changing too, Tick rebuilds script dependencies and migrates both changes together.
		if ( previous.Length == 0 || incoming is null || IncomingThisHotload.Count > 0 || retryPackageMigration )
		{
			return null;
		}

		lock ( MixingThread.LockObject )
		{
			try
			{
				HotloadManager.DoSwap();
				return null;
			}
			catch ( Exception e ) when ( e is not OutOfMemoryException )
			{
				return e;
			}
		}
	}

	public void Tick()
	{
		if ( !changedPackageDlls.Any() && IncomingThisHotload.Count == 0 && !retryPackageMigration )
		{
			return;
		}

		if ( HoldHotload?.Invoke() == true ) return;

		var hasNewAssemblies = LoadPendingChanges();
		SwapIncoming();

		if ( hasNewAssemblies )
		{
			EnrollNewAssemblies();
		}
	}

	private void EnrollNewAssemblies()
	{
		foreach ( var enroller in Enrollers.ToArray() )
		{
			try
			{
				enroller.EnrollLoadedPackages();
			}
			catch ( Exception e )
			{
				Log.Warning( e, $"Error when enrolling new assemblies for {enroller.Name}" );
			}
		}
	}

	// Separate from Tick so its closure isn't allocated on every frame
	void SwapIncoming()
	{
		lock ( MixingThread.LockObject )
		{
			var batch = IncomingThisHotload.ToArray();
			IncomingThisHotload.Clear();
			var incoming = batch.Where( assembly => !assembly.IsEditorAssembly ).Select( assembly => assembly.Assembly ).ToArray();
			using var scripts = GlobalContext.Current?.PrepareScriptHotload( incoming, HotloadManager );

			// The old packages have already been unregistered. Publish the replacements even if migration stops partway.
			var registered = false;
			void RegisterPackages()
			{
				foreach ( var assembly in batch )
				{
					TriggerRegisterEvent( assembly );
				}
				registered = true;
			}

			var hotload = HotloadManager.Hotload;
			if ( scripts is null )
			{
				hotload.RetainedAssemblies = retainedScriptAssemblies;
			}
			retainedScriptAssemblies = null;
			retryPackageMigration = false;

			try
			{
				HotloadManager.DoSwap( batch.Length > 0 ? RegisterPackages : null );
			}
			catch ( Exception e ) when ( e is not OutOfMemoryException )
			{
				if ( batch.Length > 0 && !registered )
				{
					RegisterPackages();
					OnHotloadSuccess();
				}
				// Retry an unconsumed batch once, with the same script generation retained during the walk.
				if ( hotload.GetOutgoingAssemblies().Length > 0 )
				{
					retainedScriptAssemblies = hotload.RetainedAssemblies;
					retryPackageMigration = batch.Length > 0;
				}
				log.Warning( e, "Package hotload was incomplete. The replacement packages are available." );
			}
			finally
			{
				hotload.RetainedAssemblies = null;
			}
		}
	}

	void OnHotloadSuccess()
	{
		try
		{
			OnAfterHotload?.Invoke();
		}
		catch ( Exception e ) when ( e is not OutOfMemoryException )
		{
			log.Warning( e, "Error notifying the game about the completed hotload." );
		}
	}

	public Action OnAfterHotload { get; set; }
}
