using NativeEngine;
using Sandbox.AssetCompiler;
using System;
using System.IO;

namespace Editor;

/// <summary>
/// Whether an asset's compiled file is what compiling it would make.
/// </summary>
internal enum CompileState
{
	Unknown,
	Compiled,
	NotCompiled,
	Failed,
}

internal static partial class AssetDatabase
{
	/// <summary>
	/// Whether loading an asset that changed compiles it first.
	/// </summary>
	static bool CompilesOnLoad { get; set; }

	static int suspended;

	/// <summary>
	/// Loads take compiled files as they are meanwhile: a content build is bringing them up to date.
	/// </summary>
	public static void SuspendCompilesOnLoad( bool suspend ) => suspended += suspend ? 1 : -1;

	/// <summary>
	/// The files a content build of the mounted folders holds while it writes to them, as a compile here does.
	/// </summary>
	public static IReadOnlyList<string> RootLocks { get; set; } = [];

	/// <summary>
	/// What's known of an asset's compiled file, and why it isn't compiled.
	/// </summary>
	public static (CompileState State, string Reason) StateOf( FileAsset asset )
	{
		if ( !asset.AssetType.HasDependencies || asset.AssetType.AlwaysCompiled ) return (CompileState.Compiled, "");
		if ( asset.IsPreviewed ) return asset.PreviewFailed ? (CompileState.Failed, "Compiling what's previewed failed") : (CompileState.Compiled, "");

		// Downloaded: used as it is, never compiled here
		if ( asset.CompiledFile?.Folder.IsReadOnly == true ) return (CompileState.Compiled, "");

		// A source is what was last found out about it, until anything changes
		if ( asset.LastBuild is not null || asset.CanRecompile )
		{
			return asset.LastBuild is { } build && build.ContentChanges == ContentChanges
				? (build.State, build.Reason)
				: (CompileState.Unknown, "Files changed since it was last built or checked");
		}

		return asset.HasCompiledFile ? (CompileState.Compiled, "") : (CompileState.NotCompiled, "It has no compiled file, and no source to compile");
	}

	/// <summary>
	/// A content build found an asset's compiled file to be current when this many files had changed, or no longer says
	/// anything about it (null).
	/// </summary>
	public static void SetBuiltAt( string source, int? contentChanges )
	{
		var path = Path.GetFullPath( source ).Replace( '\\', '/' );
		if ( FolderOf( path ) is not { } folder || Find( path[folder.Path.Length..] ) is not { } asset ) return;

		// Another folder's file of the same name can be the one that's used
		if ( contentChanges is not null && !path.Equals( asset.SourceFile?.FullPath, StringComparison.OrdinalIgnoreCase ) ) return;
		asset.LastBuild = contentChanges is { } at ? new( CompileState.Compiled, "", at ) : null;
	}

	/// <summary>
	/// Compiles an asset where it is, and whatever it reads that's out of date. Everything it generates too with
	/// <paramref name="full"/>, current or not.
	/// </summary>
	public static bool Compile( FileAsset asset, bool full )
	{
		ThreadSafe.AssertIsMainThread();
		if ( asset.IsTrivialChild || !asset.CanRecompile ) return false;
		if ( asset.IsPreviewed ) return Preview( asset, asset.PreviewSource );

		return CompileFile( asset, new( AssetCompilers.Options with { KeepCurrentChildren = !full } ), force: full, onLoad: false );
	}

	static bool CompileFile( FileAsset asset, AssetBuilder builder, bool force, bool onLoad )
	{
		// Never while a content build, here or in another process, is writing the same files. One the user asks for has
		// the editor's own build let go of them first: it carries on afterwards
		var locks = LockRoots();
		if ( locks is null && !onLoad && EditorContentBuild.Yield() ) locks = LockRoots();
		if ( locks is null )
		{
			Log.Warning( $"Not compiling {asset}: a content build is running" );
			asset.LastBuild = new( CompileState.Unknown, "A content build is running", ContentChanges );
			return false;
		}

		BuildOutcome outcome;
		try
		{
			outcome = builder.Build( asset.SourceFile.FullPath, null, force );
		}
		finally
		{
			foreach ( var file in locks ) file.Dispose();
		}
		AssetCompilers.LogMessages( builder.Messages );

		// What reads the files it wrote is the content build's to compile. The watcher reporting them later is no other change
		if ( builder.Written.Count > 0 )
		{
			RegisterOutputs( builder.Written );
			ContentChanged();
		}

		asset.LastBuild = outcome switch
		{
			BuildOutcome.Failed => new( CompileState.Failed, "Its last compile failed", ContentChanges ),
			BuildOutcome.Unknown => new( CompileState.Unknown, "It doesn't say what it read, so the content build decides", ContentChanges ),
			_ => new( CompileState.Compiled, "", ContentChanges ),
		};
		return outcome != BuildOutcome.Failed;
	}

	/// <summary>
	/// Compiles running on this thread, which hold the locks for the ones they need.
	/// </summary>
	static int lockDepth;

	/// <summary>
	/// Holds the roots until each of these is disposed. Null if something else does.
	/// </summary>
	static List<IDisposable> LockRoots()
	{
		var held = new List<IDisposable> { new LockDepth() };
		if ( lockDepth > 1 ) return held;

		foreach ( var path in RootLocks )
		{
			try
			{
				Directory.CreateDirectory( Path.GetDirectoryName( path ) );
				held.Add( new FileStream( path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None ) );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				foreach ( var file in held ) file.Dispose();
				return null;
			}
		}
		return held;
	}

	sealed class LockDepth : IDisposable
	{
		public LockDepth() => lockDepth++;
		public void Dispose() => lockDepth--;
	}

	/// <summary>
	/// Before code loads an asset's compiled file: compiles it if it changed. False if that failed.
	/// </summary>
	public static bool EnsureCurrentForLoad( FileAsset asset )
	{
		if ( !CompilesOnLoad || !ThreadSafe.IsMainThread || AssetToBuildFor( asset ) is not { } built ) return true;

		// Something changed since it was last built or checked: compile this one asset now, if it isn't current. What
		// else the change affects is the content build's to compile. Once per change, as that says all it can.
		if ( StateOf( built ).State == CompileState.Unknown && built.CanRecompile && built.LastBuild?.ContentChanges != ContentChanges )
		{
			if ( suspended > 0 || g_pResourceSystem.IsInFrameUpdate() ) return true;

			// A load of it from inside its own compile reads the file there is
			built.LastBuild = new( CompileState.Unknown, "It's being compiled", ContentChanges );

			var builder = new AssetBuilder( AssetCompilers.Options ) { LeaveUnknown = true };
			CompileFile( built, builder, force: false, onLoad: true );
			if ( builder.Written.Count > 0 ) log.Info( $"Compiled {built}, which was loaded and had changed" );
		}

		return StateOf( built ).State != CompileState.Failed;
	}

	/// <summary>
	/// The asset whose compile makes this one: itself, unless others generate it. Null if none of them can be compiled
	/// here.
	/// </summary>
	static FileAsset AssetToBuildFor( FileAsset asset )
	{
		var seen = new HashSet<FileAsset>();
		var folder = asset.TopFolder;
		while ( seen.Add( asset ) )
		{
			var parents = Parents( asset, false );
			if ( parents.Count == 0 ) break;

			// Compiling one in another folder would write there, where this one hides it
			var parent = parents.OfType<FileAsset>().FirstOrDefault( x => x.TopFolder == folder && x.CanRecompile );
			if ( parent is null ) return null;
			asset = parent;
		}
		return asset;
	}

	/// <summary>
	/// Compiles this instead of an asset's source, for what loads it to show without it being saved.
	/// </summary>
	public static bool Preview( FileAsset asset, string source )
	{
		ThreadSafe.AssertIsMainThread();
		if ( asset.SourceFile is not { } file || !asset.CanRecompile ) return false;

		asset.PreviewSource = source;
		var compiled = AssetCompilers.CompileInMemory( file.FullPath, System.Text.Encoding.UTF8.GetBytes( source ) );
		asset.PreviewFailed = compiled is null;
		if ( compiled is null ) return false;

		Replace( asset, [.. compiled.SkipLast( 1 ).Select( x => (x.Path[..^2], x.Data) ), (asset.ResourceName, compiled[^1].Data)] );
		return true;
	}

	/// <summary>
	/// Has these resources load from memory, and the ones the last preview of the asset replaced from their files again.
	/// </summary>
	static void Replace( FileAsset asset, IReadOnlyList<(string Name, byte[] Data)> resources )
	{
		var names = resources.Select( x => x.Name ).ToList();
		var before = asset.PreviewedResources.Except( names, StringComparer.OrdinalIgnoreCase ).ToList();
		foreach ( var name in before ) SetReplacement( name, null );
		foreach ( var (name, data) in resources ) SetReplacement( name, data );
		asset.PreviewedResources = names;
		Reload( [.. before, .. names] );
	}

	/// <summary>
	/// Goes back to an asset's compiled file.
	/// </summary>
	public static void EndPreview( FileAsset asset )
	{
		ThreadSafe.AssertIsMainThread();
		if ( !asset.IsPreviewed ) return;

		asset.PreviewSource = null;
		asset.PreviewFailed = false;
		Replace( asset, [] );
	}

	static unsafe void SetReplacement( string name, byte[] data )
	{
		fixed ( byte* pointer = data ) g_pResourceSystem.SetReplacementData( name, (IntPtr)pointer, data?.Length ?? 0 );
	}

	/// <summary>
	/// Resources held so they stay loaded, by name.
	/// </summary>
	static readonly Dictionary<string, HResourceManifest> kept = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Loads an asset's resource and keeps it loaded. True once it is.
	/// </summary>
	public static bool KeepLoaded( FileAsset asset )
	{
		if ( !kept.TryGetValue( asset.ResourceName, out var manifest ) )
			kept[asset.ResourceName] = manifest = g_pResourceSystem.LoadResourceInManifest( asset.ResourceName );
		return manifest.IsNull || g_pResourceSystem.IsManifestLoaded( manifest );
	}

	public static void StopKeepingLoaded( FileAsset asset )
	{
		if ( kept.Remove( asset.ResourceName, out var manifest ) && !manifest.IsNull ) g_pResourceSystem.DestroyResourceManifest( manifest );
	}
}
