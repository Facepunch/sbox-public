using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text;

namespace Sandbox.ContentBuild;

/// <param name="Mod">Mount name; compiled outputs are staged under it.</param>
/// <param name="Path">Content root; compiled outputs are published beside their sources.</param>
/// <param name="StateDirectory">Records, journal and staging. Outside every root, on the same volume as this one.</param>
public sealed record ContentRoot( string Mod, string Path, string StateDirectory )
{
	/// <summary>
	/// Publish staged transient files in this root with the resource that generated them.
	/// </summary>
	public bool PublishTransientsWithAssets { get; init; }

	/// <summary>
	/// Authored assets shipped as shared engine content alongside local projects.
	/// </summary>
	public bool SharedRuntimeAssets { get; init; }

	/// <summary>
	/// Downloaded cloud dependencies of this root, prepared before the content graph is built.
	/// </summary>
	public string CloudAssetsDirectory { get; init; }

	/// <summary>
	/// The relative files from the cloud mount to publish for use at runtime.
	/// </summary>
	[System.Text.Json.Serialization.JsonIgnore]
	public string CloudRuntimeManifest => System.IO.Path.Combine( StateDirectory, "cloud-runtime.json" );
}

/// <param name="Finished">Compiles finished.</param>
/// <param name="Total">Compiles known so far, finished, running or to come. Sources are checked as what they read settles, so it grows when a compile changes what others read.</param>
/// <param name="Compiling">Mount names of the roots compiling.</param>
/// <param name="Compiled">The source whose compile just finished, if one did, unless it runs again or was cancelled.</param>
/// <param name="Running">The sources compiling now.</param>
/// <param name="Error">Why <paramref name="Compiled"/> failed or was blocked; null if it built.</param>
public readonly record struct BuildProgress( int Finished, int Total, IReadOnlyList<string> Compiling, string Compiled, IReadOnlyList<string> Running, string Error );

public sealed class BuildRequest
{
	/// <summary>
	/// Every root the build mounts, in mount order: a root shadows the ones before it. One graph covers
	/// them all, so a compile that reads another root's output waits for it, and fails with it.
	/// </summary>
	public IReadOnlyList<ContentRoot> Roots { get; init; } = [];

	/// <summary>Build only the shader nodes, leaving unrelated records alone.</summary>
	public bool ShadersOnly { get; init; }

	/// <summary>Packaging cannot silently omit a download that conflicts with an unowned local file.</summary>
	public bool RequireCloudOutputs { get; init; }

	/// <summary>
	/// Shipped content available to compilers, mounted before the writable roots. Not inventoried, compiled,
	/// locked or recorded by this build: installed editors consume engine content and build their projects.
	/// </summary>
	public IReadOnlyList<(string Mod, string Path)> ReadOnlyMounts { get; init; } = [];

	/// <summary>
	/// Prepare the roots' cloud mounts while their build locks are held, before any compiler reads them.
	/// </summary>
	public Func<CancellationToken, Task<bool>> PrepareCloudAssets { get; init; }

	/// <summary>
	/// Whether to publish a root's cloud files. The editor skips roots whose cloud refresh failed.
	/// </summary>
	public Func<ContentRoot, bool> CanPublishCloudAssets { get; init; }

	/// <summary>
	/// Other writable roots a compile may write into, by mod name: the editor's transient folder ("transient"),
	/// where game resources put the textures they generate. Files there are named after their recipe and
	/// shared by every root's assets that make them, so they are recorded by mod (a missing one rebuilds its
	/// asset, in whichever project mounts the folder) but never compared or deleted here: the editor's orphan
	/// collector removes the ones nothing uses.
	/// </summary>
	public IReadOnlyDictionary<string, string> OutputRoots { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// Where else a file of an output root may already be. A recorded or adopted file found there is present.
	/// Nothing is written or deleted there.
	/// </summary>
	public IReadOnlyDictionary<string, string> OutputFallbacks { get; init; } = new Dictionary<string, string>();

	/// <summary>
	/// What a compile mounts, by mod name, each shadowing the ones before: each output root after its fallback,
	/// so what is written there wins over its fallback, then the read-only mounts and the roots. Root outputs
	/// win over same-named files in the other mounts.
	/// </summary>
	public IReadOnlyList<(string Mod, string Path)> Mounts =>
	[
		.. OutputRoots.SelectMany( x => OutputFallbacks.TryGetValue( x.Key, out var fallback ) ? [(x.Key, fallback), (x.Key, x.Value)] : new[] { (x.Key, x.Value) } ),
		.. ReadOnlyMounts,
		.. Roots.Select( x => (x.Mod, x.Path) ),
	];

	/// <summary>
	/// Absolute paths of sources, or folders of them, to build with whatever they read; null builds every
	/// root and removes outputs of sources that are gone.
	/// </summary>
	public IReadOnlyList<string> Select { get; init; }

	public bool Force { get; init; }
	public IReadOnlyList<string> CompilerArgs { get; init; } = [];

	/// <summary>
	/// Compiles at once. 1 hands them out one at a time, from the calling thread.
	/// </summary>
	public int MaxJobs { get; init; } = Environment.ProcessorCount;

	/// <summary>
	/// Whether another compile may start beside the ones running, asked again as each finishes; one always runs.
	/// </summary>
	public Func<bool> CanStartJob { get; init; }

	/// <summary>
	/// Called on the scheduling thread when a compile starts or finishes.
	/// </summary>
	public Action<BuildProgress> CompileProgress { get; init; }

	public Action<string> JobFinished { get; init; }

	/// <summary>
	/// The files a publication just replaced, added or deleted, as soon as it has, on the thread that settles jobs.
	/// </summary>
	public Action<IReadOnlyList<string>> Published { get; init; }

	/// <summary>
	/// How long to wait for another build of any of the roots (the editor or SboxBuild) to finish.
	/// </summary>
	public TimeSpan LockTimeout { get; init; } = TimeSpan.FromMinutes( 30 );

	/// <summary>
	/// Called with the root's path every so often while another build holds it.
	/// </summary>
	public Action<string> Waiting { get; init; }

	/// <summary>
	/// Called after a job's files are in place and before its record is written. Tests throw here to
	/// interrupt a publication.
	/// </summary>
	internal Action<string> BeforeCommit { get; init; }
}

/// <summary>
/// Assets are named root-relative when the build has one root, "mod:path" when it has several.
/// </summary>
public sealed class BuildReport
{
	/// <summary>
	/// Every compile started, in order. An asset can compile again after a describe miss or if cleanup removes an output read during ownership recovery.
	/// </summary>
	public List<string> Jobs { get; } = [];
	public List<string> Described { get; } = [];

	/// <summary>
	/// Wall time of each phase of the build, in order.
	/// </summary>
	public List<(string Phase, TimeSpan Time)> Phases { get; } = [];

	/// <summary>
	/// Compiler jobs by source extension and mode (".vmdl compile"): how many, and their time added up.
	/// </summary>
	public Dictionary<string, (int Jobs, TimeSpan Time)> JobTime { get; } = [];

	/// <summary>
	/// Outputs built without this build (before it had a record of them, or by the editor compiling one asset
	/// by itself) and still current: recorded, not compiled.
	/// </summary>
	public List<string> Adopted { get; } = [];
	public List<string> Failed { get; } = [];
	public List<string> Blocked { get; } = [];
	public List<string> Unsupported { get; } = [];
	public List<string> Removed { get; } = [];
	public List<string> Warnings { get; } = [];

	/// <summary>Local files prevented publication of required cloud assets, leaving the shipping manifest incomplete.</summary>
	public bool HasCloudConflicts { get; internal set; }

	/// <summary>
	/// Why each source in <see cref="Failed"/> or <see cref="Blocked"/> is there: what went wrong, then what its
	/// compile logged if one failed.
	/// </summary>
	public Dictionary<string, string> Errors { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Compiles that read another asset's output their description didn't list, so they ran before it
	/// and had to run again. Zero for every supported case; anything else is a describe bug.
	/// </summary>
	public int DescribeMisses { get; set; }
	public bool Cancelled { get; set; }

	/// <summary>
	/// Why the build couldn't run at all, e.g. another build holds a root.
	/// </summary>
	public string Error { get; set; }

	/// <summary>
	/// Absolute paths of outputs this build wrote, deleted or adopted, for whoever caches what's on disk.
	/// </summary>
	public List<string> Changed { get; } = [];

	/// <summary>
	/// Absolute paths of the sources whose outputs are current after the build (a hidden source when the one hiding
	/// it is). Why the rest aren't is in <see cref="Log"/>.
	/// </summary>
	public HashSet<string> Current { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>Published files owned by current assets, shaders and cloud dependencies, including unchanged files.</summary>
	public Dictionary<string, string> OutputHashes { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Absolute paths of the files in other output roots (<see cref="BuildRequest.OutputRoots"/>) that a record
	/// of the build's roots lists after the build. Whoever removes unused files there has to leave these.
	/// </summary>
	public HashSet<string> SharedOutputs { get; } = new( StringComparer.OrdinalIgnoreCase );

	/// <summary>
	/// Every mounted root has accounted for its live sources with damaged records, so transient cleanup can run.
	/// </summary>
	public bool CanCleanSharedOutputs { get; internal set; }

	public StringBuilder Log { get; } = new();

	public bool Success => Error is null && !Cancelled && Failed.Count == 0 && Blocked.Count == 0 && Unsupported.Count == 0;
}

/// <summary>
/// Builds content roots. Each source asset is a node; an edge means its compile reads another asset's
/// compiled output, in any root of the build. Edges come from describing the current source of every
/// asset whose inputs changed (or that was never built), and from the last successful build of the rest,
/// whose inputs didn't change. Compiles run once everything they read is current, and report what they
/// actually read, which checks the description. An asset whose record still holds isn't compiled.
/// Records, publication and ownership stay per root. A child a compile declares (<see cref="ChildSource"/>, a texture many
/// materials generate) is a node too, whose source is the bytes its record keeps: it builds once, before what reads it.
/// </summary>
public static class ContentBuilder
{
	enum State { Waiting, Queued, Running, Clean, Committed, Failed, Blocked }

	sealed class Node
	{
		readonly HashSet<Node> prerequisites = [];
		readonly List<Node> dependents = [];

		public RootState Root;
		public string Source, Output, Name;
		/// <summary>
		/// A previously shared output that must be rebuilt in this node's asset root.
		/// </summary>
		public string RelocatingOutput;
		public AssetKind Kind;
		public AssetRecord Record { get; private set; }
		public IReadOnlySet<Node> Prerequisites => prerequisites;
		public IReadOnlyList<Node> Dependents => dependents;
		public int UnsettledPrerequisites { get; private set; }
		public bool InReadyCandidates;
		public bool Planned;
		public State State { get; private set; }
		public long Started, Committed;
		public DateTime Launched;
		public int Misses;
		public (AssetRecord Record, int Settled, string Reason, List<(int Index, long Size, long Time)> InputRestamp)? Own;
		public bool Final => State is State.Clean or State.Committed or State.Failed or State.Blocked;

		public bool AddPrerequisite( Node prerequisite )
		{
			if ( !prerequisites.Add( prerequisite ) ) return false;
			prerequisite.dependents.Add( this );
			if ( !prerequisite.Final ) UnsettledPrerequisites++;
			return true;
		}

		public State TransitionState( State state )
		{
			var previous = State;
			State = state;
			return previous;
		}

		public int DecrementUnsettled() => --UnsettledPrerequisites;

		public void AssignRecord( AssetRecord record ) => Record = record;

		public void ResetForRetry()
		{
			State = State.Waiting;
			Planned = false;
			Own = null;
			prerequisites.Clear();
			dependents.Clear();
			UnsettledPrerequisites = 0;
			InReadyCandidates = false;
			Misses = 0;
		}
	}

	/// <summary>
	/// Builds with a compiler that may keep workers for the next build: whoever made it calls <see cref="IAssetCompiler.Finished"/>.
	/// </summary>
	public static BuildReport Build( BuildRequest request, IAssetCompiler compiler, CancellationToken token = default )
	{
		using var run = new Run( request, compiler, token, false );
		return run.Execute().GetAwaiter().GetResult();
	}

	/// <summary>
	/// The same build, yielding while compilers run and while it reads records and lists sources. Planning, publication
	/// and callbacks resume on the caller's synchronization context, so the editor can keep ticking without moving engine
	/// calls to worker threads.
	/// </summary>
	public static async Task<BuildReport> BuildAsync( BuildRequest request, IAssetCompiler compiler, CancellationToken token = default )
	{
		using var run = new Run( request, compiler, token, true );
		return await run.Execute();
	}

	/// <summary>
	/// The file a build holds exclusively, from any process, while it builds the root.
	/// </summary>
	public static string LockFile( ContentRoot root ) => Path.Combine( root.StateDirectory, "lock" );

	/// <summary>
	/// One root of the build: its sources, its records, and where its files go.
	/// </summary>
	sealed class RootState( ContentRoot def, IReadOnlyDictionary<string, string> outputRoots, IReadOnlyDictionary<string, string> fallbacks )
	{
		public readonly ContentRoot Def = def;
		public readonly string Directory = Path.GetFullPath( def.Path ).TrimEnd( Path.DirectorySeparatorChar ) + Path.DirectorySeparatorChar;
		public RecordStore Store;
		public readonly Dictionary<string, (string Output, AssetKind Kind)> Inventory = new( StringComparer.OrdinalIgnoreCase );
		public readonly Dictionary<string, string> SourceOf = new( StringComparer.OrdinalIgnoreCase );

		/// <summary>
		/// The child sources in the inventory, by source: no file is there.
		/// </summary>
		public readonly Dictionary<string, ChildSource> Declared = new( StringComparer.OrdinalIgnoreCase );

		const string TransientPrefix = "transient:";

		/// <summary>
		/// Sources that will publish to each formerly shared transient path in this root.
		/// </summary>
		public Dictionary<string, List<string>> RelocatingOwners;

		/// <summary>
		/// Group old shared outputs and their existing local co-owners by the destination they will publish to.
		/// </summary>
		public void IndexRelocatingOutputs()
		{
			var records = Store.All.Values.Where( x => Inventory.ContainsKey( x.Source ) );
			var moving = records.SelectMany( x => x.Outputs.Keys )
				.Where( key => key.StartsWith( TransientPrefix, StringComparison.OrdinalIgnoreCase ) )
				.Select( LocalKey ).Distinct( StringComparer.OrdinalIgnoreCase );
			RelocatingOwners = moving.ToDictionary( key => key, _ => new List<string>(), StringComparer.OrdinalIgnoreCase );
			if ( RelocatingOwners.Count == 0 ) return;

			foreach ( var record in records )
			{
				foreach ( var key in record.Outputs.Keys )
				{
					if ( RelocatingOwners.TryGetValue( LocalKey( key ), out var owners ) )
						owners.Add( record.Source );
				}
			}
		}

		/// <summary>
		/// The output key after a transient becomes local to its root.
		/// </summary>
		public static string LocalKey( string key ) => key.StartsWith( TransientPrefix, StringComparison.OrdinalIgnoreCase ) ? key[TransientPrefix.Length..] : key;

		public string Relative( string path ) => Path.GetRelativePath( Directory, path ).Replace( '\\', '/' );

		bool IsLocalTransient( string mod ) =>
			Def.PublishTransientsWithAssets && string.Equals( mod, "transient", StringComparison.OrdinalIgnoreCase );

		public string InRoot( string path )
		{
			if ( string.IsNullOrEmpty( path ) ) return null;
			var full = Path.GetFullPath( path );
			return full.StartsWith( Directory, StringComparison.OrdinalIgnoreCase ) ? Relative( full ) : null;
		}

		/// <summary>
		/// Where a staged file is published, as an output key: root-relative for this root, "mod:path" for
		/// another output root, null for anywhere else.
		/// </summary>
		public string OutputKey( string staged, string staging )
		{
			var parts = Path.GetRelativePath( staging, staged ).Replace( '\\', '/' ).Split( '/', 2 );
			if ( parts.Length < 2 || parts[0] == ".." ) return null;
			if ( string.Equals( parts[0], Def.Mod, StringComparison.OrdinalIgnoreCase ) || IsLocalTransient( parts[0] ) ) return parts[1];
			return outputRoots.Keys.FirstOrDefault( x => string.Equals( x, parts[0], StringComparison.OrdinalIgnoreCase ) ) is { } mod ? $"{mod}:{parts[1]}" : null;
		}

		/// <summary>
		/// The output key of a file on disk, or null if it isn't somewhere this root's assets write.
		/// </summary>
		public string Key( string path )
		{
			if ( InRoot( path ) is { } rel ) return rel;

			var full = Path.GetFullPath( path );
			foreach ( var (mod, dir) in outputRoots.Concat( fallbacks ) )
			{
				if ( IsLocalTransient( mod ) ) continue;

				var root = Path.GetFullPath( dir ).TrimEnd( Path.DirectorySeparatorChar ) + Path.DirectorySeparatorChar;
				if ( full.StartsWith( root, StringComparison.OrdinalIgnoreCase ) ) return $"{mod}:{Path.GetRelativePath( root, full ).Replace( '\\', '/' )}";
			}
			return null;
		}

		/// <summary>
		/// Where an output key's file is now: where it is written, else, for another output root, its fallback.
		/// Null if it is in neither.
		/// </summary>
		public string Locate( string key )
		{
			if ( Resolve( key ) is { } path && File.Exists( path ) ) return path;

			var colon = key.IndexOf( ':' );
			if ( colon < 0 || fallbacks.FirstOrDefault( x => string.Equals( x.Key, key[..colon], StringComparison.OrdinalIgnoreCase ) ).Value is not { } dir ) return null;

			var root = Path.GetFullPath( dir ).TrimEnd( Path.DirectorySeparatorChar ) + Path.DirectorySeparatorChar;
			var fallback = Path.GetFullPath( Path.Combine( root, key[(colon + 1)..] ) );
			return fallback.StartsWith( root, StringComparison.OrdinalIgnoreCase ) && File.Exists( fallback ) ? fallback : null;
		}

		/// <summary>
		/// Where an output key is on disk, or null if its root isn't mounted in this build. A key that would
		/// leave its root (a hand-edited or foreign record) resolves nowhere, so it is never touched.
		/// </summary>
		public string Resolve( string key )
		{
			var colon = key.IndexOf( ':' );
			var dir = colon < 0 ? Def.Path : outputRoots.FirstOrDefault( x => string.Equals( x.Key, key[..colon], StringComparison.OrdinalIgnoreCase ) ).Value;
			if ( dir is null ) return null;

			var root = Path.GetFullPath( dir ).TrimEnd( Path.DirectorySeparatorChar ) + Path.DirectorySeparatorChar;
			var path = Path.GetFullPath( Path.Combine( root, key[(colon + 1)..] ) );
			return path.StartsWith( root, StringComparison.OrdinalIgnoreCase ) ? DiskCase.Respell( root, path ) : null;
		}
	}

	sealed class Run( BuildRequest request, IAssetCompiler compiler, CancellationToken token, bool asynchronous ) : IDisposable
	{
		readonly BuildReport report = new();
		IReadOnlySet<string> shaders;

		// Cancels the compiles still running when the build stops on an error; the caller's token cancels them too
		readonly CancellationTokenSource abort = CancellationTokenSource.CreateLinkedTokenSource( token );

		public void Dispose() => abort.Dispose();
		readonly List<RootState> roots = request.Roots.Select( x => new RootState( x, request.OutputRoots, request.OutputFallbacks ) ).ToList();
		readonly Dictionary<(RootState, string), Node> nodes = new( new NodeKey() );
		readonly List<Node> unplanned = [];
		readonly List<Node> readyCandidates = [];
		int waitingUnrecorded;
		readonly Dictionary<SpecialDependency, uint?> fingerprints = [];
		readonly IReadOnlyList<(string Mod, string Path)> mounts = request.Mounts;
		readonly Dictionary<string, string> arguments = ParseArguments( request.CompilerArgs );
		readonly List<(string Source, string Visible)> hidden = [];

		// The compiles that declared each child source this build: another declaration must agree with theirs, and one of
		// theirs failing keeps what it read before
		readonly Dictionary<(RootState, string), List<Node>> declarers = new( new NodeKey() );
		long clock;
		int jobs;
		int settled;
		readonly ConcurrentBag<int> freeStaging = [];

		public async Task<BuildReport> Execute()
		{
			foreach ( var root in roots )
			{
				if ( roots.Any( x => x.InRoot( root.Def.StateDirectory ) is not null ) )
					throw new ArgumentException( $"The state directory of {root.Def.Mod} can't be inside a content root" );
			}

			// One build of a root at a time, from any process: recovery and publication rewrite its files.
			// Every root is held for the whole build, taken in one order so two builds can't deadlock.
			var locks = new List<FileStream>();
			var phase = Stopwatch.StartNew();
			void Phase( string name )
			{
				report.Phases.Add( (name, phase.Elapsed) );
				phase.Restart();
			}

			try
			{
				foreach ( var root in roots.OrderBy( x => Path.GetFullPath( x.Def.StateDirectory ), StringComparer.OrdinalIgnoreCase ) )
				{
					if ( !Lock( root.Def, locks ) )
					{
						if ( token.IsCancellationRequested ) report.Cancelled = true;
						else report.Error = $"another content build of {root.Def.Path} is running";
						return report;
					}
				}

				shaders = compiler.PrepareShaders();
				if ( shaders.Count > 0 ) Phase( "shader inventory" );

				if ( request.PrepareCloudAssets is { } prepare )
				{
					if ( !await prepare( token ) )
					{
						report.Error = "Could not prepare cloud assets";
						return report;
					}
					Phase( "cloud assets" );
				}

				var deleted = new Dictionary<RootState, List<AssetRecord>>();
				TimeSpan recordsTime = default, typesTime = default, scanTime = default, deletedTime = default;
				void Load()
				{
					var step = new Stopwatch();
					foreach ( var root in roots )
					{
						step.Restart();
						root.Store = new RecordStore( root.Resolve, root.Def.StateDirectory );
						DeleteStaging( Path.Combine( root.Def.StateDirectory, "staging" ) );
						recordsTime += step.Elapsed;

						step.Restart();
						var classify = Inventory( root );
						typesTime += classify;
						scanTime += step.Elapsed - classify;

						if ( request.Select is null )
						{
							step.Restart();
							deleted[root] = root.Store.All.Values.Where( x => !root.Inventory.ContainsKey( x.Source ) && !File.Exists( Path.Combine( root.Def.Path, x.Source ) ) ).ToList();
							deletedTime += step.Elapsed;
						}
					}
				}

				// Every record read and every file listed: not on the caller's thread when it's the editor's
				if ( asynchronous ) await Task.Run( Load );
				else Load();

				var cloudAuthored = roots.Where( x => x.Def.CloudAssetsDirectory is not null || x.Def.SharedRuntimeAssets )
					.ToDictionary( x => x, x => x.SourceOf.Keys.ToHashSet( StringComparer.OrdinalIgnoreCase ) );

				// A source whose output a later root also builds is hidden (sounds/x.wav under sounds/x.mp3 too):
				// the compiler and the runtime only ever find the later one. It isn't built, and what it built
				// before is left alone.
				for ( var i = 0; i < roots.Count; i++ )
				{
					var root = roots[i];
					// Drawing loads core archives by physical path even if an addon shadows them.
					foreach ( var source in root.Inventory.Keys.Where( x => root.Inventory[x].Kind != AssetKind.Shader && roots.Skip( i + 1 ).Any( r => r.SourceOf.ContainsKey( root.Inventory[x].Output ) ) ).ToList() )
					{
						var output = root.Inventory[source].Output;
						var visible = roots.Last( r => r.SourceOf.ContainsKey( output ) );
						hidden.Add( (Absolute( root, source ), Absolute( visible, visible.SourceOf[output] )) );
						root.SourceOf.Remove( output );
						root.Inventory.Remove( source );
					}
				}

				if ( token.IsCancellationRequested ) { report.Cancelled = true; return report; }
				foreach ( var (root, records) in deleted ) RemoveDeletedSources( root, records );
				RemoveDeferredOutputs();
				if ( report.Error is not null ) return report;

				if ( !request.ShadersOnly ) PublishCloudAssets( cloudAuthored );
				if ( report.Error is not null ) return report;

				if ( request.ShadersOnly )
				{
					foreach ( var root in roots )
						foreach ( var entry in root.Inventory.Where( x => x.Value.Kind == AssetKind.Shader ) )
							Add( root, entry.Key );
				}
				else
				{
					foreach ( var selected in request.Select ?? roots.Select( x => x.Def.Path ).ToList() ) Select( selected );
				}

				// After selecting, which only takes files: a child source is built for what reads it
				foreach ( var root in roots )
				{
					foreach ( var record in root.Store.All.Values.Where( x => x.Input is not null ).ToList() )
					{
						if ( Declare( new ChildSource( Absolute( root, record.Source ), record.Fingerprint, record.Input ) ) is { } error )
							report.Log.AppendLine( $"{Name( root, record.Source )}: not built as a child source: {error}" );
					}
				}
				Phase( $"inventory (records {recordsTime.TotalSeconds:F1}s, types {typesTime.TotalSeconds:F1}s, scan {scanTime.TotalSeconds:F1}s, deleted {deletedTime.TotalSeconds:F1}s)" );

				foreach ( var root in roots.Where( x => x.Def.PublishTransientsWithAssets ) )
					root.IndexRelocatingOutputs();

				var planTimings = await Plan();
				Phase( $"describe and adopt (fp {planTimings.Fp.TotalSeconds:F1}s, own {planTimings.Own.TotalSeconds:F1}s, desc {planTimings.Desc.TotalSeconds:F1}s, adopt {planTimings.Adopt.TotalSeconds:F1}s)" );
				if ( token.IsCancellationRequested ) { report.Cancelled = true; return report; }

				var schedSw = Stopwatch.StartNew();
				while ( true )
				{
					await Schedule();
					if ( token.IsCancellationRequested ) { report.Cancelled = true; return report; }
					if ( !RemoveDeferredOutputs() ) break;

					// Readers may have settled against an output while its last owner was still unknown.
					readyCandidates.Clear();
					unplanned.Clear();
					waitingUnrecorded = 0;
					foreach ( var node in nodes.Values )
					{
						if ( node.State == State.Failed ) report.Failed.Remove( node.Name );
						if ( node.State == State.Blocked ) report.Blocked.Remove( node.Name );
						node.ResetForRetry();
						unplanned.Add( node );
						if ( node.Record is null ) waitingUnrecorded++;
					}
				}

				if ( report.Error is not null ) return report;
				if ( request.Select is null ) RemoveUnread();
				Settle();
				var schedTime = schedSw.Elapsed;
				var saveSw = Stopwatch.StartNew();
				void SaveIndices()
				{
					foreach ( var root in roots ) root.Store.SaveIndex();
				}
				if ( asynchronous ) await Task.Run( SaveIndices );
				else SaveIndices();
				Phase( $"compile and publish (sched {schedTime.TotalSeconds:F1}s, save {saveSw.Elapsed.TotalSeconds:F1}s)" );
				return report;
			}
			catch ( OperationCanceledException ) when ( token.IsCancellationRequested )
			{
				report.Cancelled = true;
				return report;
			}
			finally
			{
				foreach ( var held in locks ) held.Dispose();
			}
		}

		void PublishCloudAssets( Dictionary<RootState, HashSet<string>> cloudAuthored )
		{
			foreach ( var (root, authored) in cloudAuthored )
				authored.UnionWith( root.Store.All.Values.SelectMany( record => record.Outputs.Keys ) );

			var shared = cloudAuthored.Where( x => x.Key.Def.SharedRuntimeAssets ).SelectMany( x => x.Value )
				.ToHashSet( StringComparer.OrdinalIgnoreCase );
			// Assets available only through another build root might be absent when this one ships.
			foreach ( var (root, authored) in cloudAuthored )
			{
				if ( root.Def.CloudAssetsDirectory is null || request.CanPublishCloudAssets?.Invoke( root.Def ) == false ) continue;
				authored.UnionWith( shared );
				try { Changed( CloudAssetOutputs.Publish( root.Def, root.Resolve, authored, report, request.RequireCloudOutputs ) ); }
				catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or PublishFailedException )
				{
					var message = $"Could not publish cloud assets in {root.Def.Path}: {e.Message}";
					if ( request.Select is { } selection && !selection.Any( path => ContentRoots.IntersectsSelection( root.Def, path ) ) )
					{
						report.Warnings.Add( message );
						continue;
					}
					report.Error = message;
					return;
				}
			}
		}

		/// <summary>
		/// What the build ended up knowing: which sources are current, and the shared files records own. A hidden
		/// source is as current as the one hiding it, which is what the runtime finds.
		/// </summary>
		void Settle()
		{
			report.CanCleanSharedOutputs = roots.All( root => !root.Store.HasUnknownOwners );
			bool cleanupBlocked = false;
			foreach ( var root in roots )
			{
				foreach ( var key in root.Store.All.Values.SelectMany( x => x.Outputs.Keys ).Where( Shared ) )
				{
					if ( root.Resolve( key ) is { } path ) report.SharedOutputs.Add( path );
				}

				if ( request.Select is not null ) continue;

				try
				{
					foreach ( var (source, damagedRecord) in root.Store.OwnersBlockingCleanup() )
					{
						var name = Name( root, source );
						var error = $"cleanup is blocked by damaged record {damagedRecord}. Rebuild the source with its compiler and root visible, or restore its last known-good record.";
						if ( !report.Failed.Contains( name ) ) report.Failed.Add( name );
						report.Errors[name] = error;
						report.Log.AppendLine( $"{name}: {error}" );
						cleanupBlocked = true;
					}
				}
				catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
				{
					report.Error = $"Could not check deferred cleanup in {root.Def.Path}: {e.Message}";
					return;
				}
			}

			// Readers in any mounted root may have settled against the retained outputs.
			if ( cleanupBlocked ) return;

			foreach ( var node in nodes.Values.Where( x => x.State is State.Clean or State.Committed ) )
			{
				if ( !node.Root.Declared.ContainsKey( node.Source ) )
					report.Current.Add( Absolute( node.Root, node.Source ) );
				if ( node.Root.Store.All.TryGetValue( node.Source, out var record ) )
					foreach ( var (key, stamp) in record.Outputs )
						if ( node.Root.Resolve( key ) is { } path ) report.OutputHashes[path] = stamp.Hash;
			}

			foreach ( var (source, visible) in hidden.Where( x => report.Current.Contains( x.Visible ) ) )
				report.Current.Add( source );
		}

		static string Absolute( RootState root, string source ) => Path.GetFullPath( Path.Combine( root.Def.Path, source ) );

		bool Lock( ContentRoot root, List<FileStream> held )
		{
			Directory.CreateDirectory( root.StateDirectory );
			var path = LockFile( root );
			var until = DateTime.UtcNow + request.LockTimeout;
			while ( true )
			{
				try { held.Add( new FileStream( path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None ) ); return true; }
				catch ( IOException ) when ( DateTime.UtcNow < until && !token.IsCancellationRequested )
				{
					request.Waiting?.Invoke( root.Path );
					Thread.Sleep( 100 );
				}
				catch ( IOException ) { return false; }
			}
		}

		string Name( RootState root, string source ) => roots.Count == 1 ? source : $"{root.Def.Mod}:{source}";

		TimeSpan Inventory( RootState root )
		{
			TimeSpan classifyTime = default;
			var sw = new Stopwatch();
			foreach ( var file in Directory.EnumerateFiles( root.Def.Path, "*", SearchOption.AllDirectories ) )
			{
				var source = root.Relative( file );
				if ( source.EndsWith( "_c", StringComparison.OrdinalIgnoreCase ) ) continue;

				sw.Restart();
				var shader = shaders.Count > 0 && shaders.Contains( Path.GetFullPath( file ) );
				if ( request.ShadersOnly && !shader ) continue;
				var outputExtension = ".shader_c";
				var kind = shader ? AssetKind.Shader : compiler.Classify( Path.GetExtension( source ), out outputExtension );
				classifyTime += sw.Elapsed;
				var output = kind is AssetKind.None or AssetKind.Unsupported ? null : Path.ChangeExtension( source, outputExtension );
				root.Store.CheckSource( source, output );

				if ( kind == AssetKind.None ) continue;
				if ( kind == AssetKind.Unsupported ) { report.Unsupported.Add( Name( root, source ) ); continue; }

				if ( root.SourceOf.TryGetValue( output, out var other ) )
				{
					var error = $"{Name( root, source )} and {other} both compile to {output}";
					report.Failed.AddRange( [Name( root, source ), Name( root, other )] );
					report.Errors[Name( root, source )] = report.Errors[Name( root, other )] = error;
					report.Log.AppendLine( error );
					root.Inventory.Remove( other );
					continue;
				}

				root.SourceOf[output] = source;
				root.Inventory[source] = (output, kind);
			}
			return classifyTime;
		}

		/// <summary>
		/// Adds a selected source, or every source under a selected folder.
		/// </summary>
		void Select( string path )
		{
			var full = Path.GetFullPath( path ).TrimEnd( Path.DirectorySeparatorChar );
			var found = false;
			foreach ( var root in roots )
			{
				if ( File.Exists( full ) && root.InRoot( full ) is { } rel && root.Inventory.ContainsKey( rel ) ) { Add( root, rel ); found = true; }
				if ( !Directory.Exists( full ) ) continue;

				var folder = full + Path.DirectorySeparatorChar;
				foreach ( var source in root.Inventory.Keys.Where( x => Path.GetFullPath( Path.Combine( root.Def.Path, x ) ).StartsWith( folder, StringComparison.OrdinalIgnoreCase ) ).ToList() )
				{
					Add( root, source );
					found = true;
				}
			}

			if ( !found && !Directory.Exists( full ) )
			{
				report.Failed.Add( path );
				report.Errors[path] = "not a source in any root";
			}
		}

		Node Add( RootState root, string source )
		{
			if ( nodes.TryGetValue( (root, source), out var node ) ) return node;

			var (output, kind) = root.Inventory[source];
			node = new Node { Root = root, Source = source, Output = output, Name = Name( root, source ), Kind = kind };
			node.AssignRecord( root.Store.All.GetValueOrDefault( source ) );
			nodes[(root, source)] = node;
			unplanned.Add( node );
			if ( node.Record is null ) waitingUnrecorded++;
			return node;
		}

		static void AddPrerequisite( Node node, Node prerequisite ) => node.AddPrerequisite( prerequisite );

		void SetRecord( Node node, AssetRecord record )
		{
			if ( node.State == State.Waiting )
			{
				if ( node.Record is null && record is not null ) waitingUnrecorded--;
				else if ( node.Record is not null && record is null ) waitingUnrecorded++;
			}

			node.AssignRecord( record );
		}

		void EnqueueReady( Node node )
		{
			if ( node.InReadyCandidates ) return;
			node.InReadyCandidates = true;
			readyCandidates.Add( node );
		}

		void SetState( Node node, State state )
		{
			var previous = node.State;
			if ( previous == state ) return;

			if ( node.Record is null )
			{
				if ( previous == State.Waiting ) waitingUnrecorded--;
				else if ( state == State.Waiting ) waitingUnrecorded++;
			}

			var wasFinal = node.Final;
			node.TransitionState( state );

			if ( state == State.Waiting && node.UnsettledPrerequisites == 0 )
				EnqueueReady( node );

			if ( !wasFinal && node.Final )
			{
				foreach ( var dependent in node.Dependents )
				{
					if ( dependent.DecrementUnsettled() == 0 && dependent.State == State.Waiting )
						EnqueueReady( dependent );
				}
			}
		}

		/// <summary>
		/// Puts a child source in the inventory of the root it's in, the latest declaration's bytes standing for it. Why it
		/// can't be, or null.
		/// </summary>
		string Declare( ChildSource child, Node declarer = null )
		{
			var root = roots.FirstOrDefault( x => x.InRoot( child.Source ) is not null );
			if ( root is null ) return $"declares {child.Source}, which is outside every root of this build";

			var source = root.InRoot( child.Source );
			if ( File.Exists( child.Source ) ) return $"declares {source}, which is a file";
			var kind = compiler.Classify( Path.GetExtension( source ), out var outputExtension );
			if ( kind is not (AssetKind.Compiled or AssetKind.Described) ) return $"declares {source}, which isn't built";

			var output = Path.ChangeExtension( source, outputExtension );
			if ( root.SourceOf.TryGetValue( output, out var other ) && !string.Equals( other, source, StringComparison.OrdinalIgnoreCase ) ) return $"declares {source}, but {other} builds {output}";

			// A path stands for one child: another compile declaring it with another fingerprint is a different one
			if ( declarer is not null && declarers.ContainsKey( (root, source) ) && root.Declared[source].Fingerprint != child.Fingerprint ) return $"declares {source}, which another compile declared differently";

			root.Store.CheckSource( source, output );
			root.Declared[source] = child;

			// Made from its declarer's bytes, as that compile's child would be, it reads no other compiled output: nothing to describe
			root.Inventory[source] = (output, AssetKind.Compiled);
			root.SourceOf[output] = source;
			if ( declarer is not null )
			{
				if ( !declarers.TryGetValue( (root, source), out var by ) ) declarers[(root, source)] = by = [];
				by.Add( declarer );
			}
			return null;
		}

		/// <summary>
		/// The child sources a compile declared, before what it read is looked up: false if one can't be, which fails it.
		/// </summary>
		bool Declare( Node node, CompileResult result )
		{
			foreach ( var child in result.Sources ?? [] )
			{
				if ( Declare( child, node ) is not { } error ) continue;
				Fail( node, error, "" );
				return false;
			}
			return true;
		}

		/// <summary>
		/// The node whose source the compiler resolved, in whichever root it is.
		/// </summary>
		Node Producer( string source )
		{
			foreach ( var root in roots )
			{
				if ( root.InRoot( source ) is { } rel && root.Inventory.ContainsKey( rel ) ) return Add( root, rel );
			}
			return null;
		}

		/// <summary>
		/// The node that publishes this compiled file, in whichever root it is.
		/// </summary>
		Node ProducerOfOutput( string file )
		{
			foreach ( var root in roots )
			{
				if ( root.InRoot( file ) is { } rel && root.SourceOf.TryGetValue( rel, out var source ) && root.Inventory.ContainsKey( source ) ) return Add( root, source );
			}
			return null;
		}

		/// <summary>
		/// Rebuild all owners of a relocated output in staging. Readers keep the last published file until a compile succeeds.
		/// </summary>
		void PlanRelocation( Node node )
		{
			var owners = node.Root.RelocatingOwners;
			if ( owners is not { Count: > 0 } || node.Record is null ) return;

			foreach ( var key in node.Record.Outputs.Keys )
			{
				var local = RootState.LocalKey( key );
				if ( !owners.Remove( local, out var sources ) ) continue;

				foreach ( var source in sources )
					Add( node.Root, source ).RelocatingOutput = local;
			}
		}

		/// <summary>
		/// Finds what every node reads: from a fresh description if its own inputs changed, otherwise from
		/// its record. Producers found are added and planned too, so a selection pulls in what it needs.
		/// </summary>
		async Task<(TimeSpan Fp, TimeSpan Own, TimeSpan Desc, TimeSpan Adopt)> Plan()
		{
			TimeSpan fpTime = default, ownTime = default, descTime = default, adoptTime = default;
			var sw = new Stopwatch();
			while ( unplanned.Count > 0 )
			{
				var pending = unplanned.ToList();
				unplanned.Clear();

				sw.Restart();
				foreach ( var node in pending )
					PlanRelocation( node );

				LoadFingerprints( pending );
				fpTime += sw.Elapsed;

				sw.Restart();
				var describable = pending.Where( x => x.Kind == AssetKind.Described ).ToList();
				var self = await CheckAll( describable, OwnDirty );
				ownTime += sw.Elapsed;

				sw.Restart();
				var describe = describable.Where( x => self[x] is not null ).ToList();
				var results = await RunJobs( describe, node => Compile( Job( node, JobMode.Describe ) ) );
				var described = new Dictionary<Node, IReadOnlyList<PrerequisiteRead>>();
				for ( var i = 0; i < describe.Count; i++ )
				{
					report.Described.Add( describe[i].Name );

					// Without a complete description nothing is known about what it reads, or declares
					if ( !results[i].Success ) Fail( describe[i], "describe failed", results[i].Log );
					else if ( Declare( describe[i], results[i] ) ) described[describe[i]] = results[i].Prerequisites;
				}
				descTime += sw.Elapsed;

				sw.Restart();
				await Adopt( pending, described );
				adoptTime += sw.Elapsed;

				foreach ( var node in pending )
				{
					node.Planned = true;
					if ( described.TryGetValue( node, out var reads ) )
					{
						foreach ( var read in reads )
						{
							var producer = Producer( read.Source );
							if ( producer is not null && producer != node ) AddPrerequisite( node, producer );
						}
					}
					else
					{
						// A recorded read is the compiled file that was read, so it finds its producer in any root of
						// this build, including one that wasn't part of the build that recorded it
						foreach ( var prerequisite in node.Record?.Prerequisites ?? [] )
						{
							var producer = ProducerOfOutput( prerequisite.File );
							if ( producer is not null && producer != node ) AddPrerequisite( node, producer );
						}

						// Editor builds and older records only have the material fingerprint. Recover its order
						// edge without invalidating the material or requiring an archive in editor builds.
						if ( shaders.Count > 0 && node.Record is { } record )
						{
							foreach ( var dependency in record.Special )
							{
								if ( dependency.ShaderSource() is { } source && shaders.Contains( source ) && Producer( source ) is { } shader && shader != node )
									AddPrerequisite( node, shader );
							}
						}
					}

					if ( node.State == State.Waiting && node.UnsettledPrerequisites == 0 )
						EnqueueReady( node );
				}
			}
			return (fpTime, ownTime, descTime, adoptTime);
		}

		/// <summary>
		/// Records outputs this build didn't make (contentbuilder, the old editor loop or a shipped install built
		/// them, or the editor compiled the asset by itself after something it was built from changed) when they are
		/// provably current: the compiler
		/// confirms every input, compiler version and argument their edit info lists is unchanged, every output is
		/// present in a root this build writes, and every other asset's compiled output the asset reads (from its
		/// fresh description, or its record) is one of those inputs, so it was read as it is now. Anything else
		/// compiles once, which records what it read.
		/// </summary>
		async Task Adopt( List<Node> pending, Dictionary<Node, IReadOnlyList<PrerequisiteRead>> described )
		{
			if ( request.Force ) return;

			var rebuilt = await CheckAll( pending.Where( x => x.State == State.Waiting && x.Record is not null ).ToList(), OutputRebuilt );
			var candidates = pending.Where( x => x.State == State.Waiting && x.Kind != AssetKind.Shader && x.RelocatingOutput is null && (x.Record is null || (rebuilt[x] && RebuiltOutside( x ))) && File.Exists( x.Root.Resolve( x.Output ) ) && (x.Kind != AssetKind.Described || described.ContainsKey( x ) || x.Record is not null) ).ToList();
			var results = await RunJobs( candidates, node => Compile( Job( node, JobMode.Adopt ) ) );

			var adopted = new List<Node>();
			for ( var i = 0; i < candidates.Count; i++ )
			{
				var (node, result) = (candidates[i], results[i]);
				if ( !result.Success ) continue;

				// Owned outputs only: a child found in another root or mount isn't this asset's to adopt
				var root = node.Root;
				var outputs = result.Outputs.Select( x => AdoptedKey( root, x ) ).Distinct( StringComparer.OrdinalIgnoreCase ).ToList();
				if ( outputs.Any( x => x is null || root.Locate( x ) is null ) || !outputs.Contains( node.Output, StringComparer.OrdinalIgnoreCase ) ) continue;

				// A child built as a source of its own (its generated texture) is that node's output, and a read of this one,
				// checked as the edit info checked what the child was made from
				var children = outputs.Where( x => !string.Equals( x, node.Output, StringComparison.OrdinalIgnoreCase ) && root.SourceOf.TryGetValue( x, out var producer ) && root.Declared.ContainsKey( producer ) ).ToList();
				outputs.RemoveAll( x => children.Contains( x, StringComparer.OrdinalIgnoreCase ) );

				// An output only it owned that this build of it doesn't make is a compile's to remove
				if ( node.Record is not null && Unshared( root, node.Record.Outputs.Keys.Where( x => !outputs.Contains( x, StringComparer.OrdinalIgnoreCase ) ), node.Source ).Any() ) continue;

				// Its own outputs (its generated textures) aren't reads
				var reads = (described.TryGetValue( node, out var fresh ) ? fresh.Select( Read ).Where( x => x.File is not null && x.Producer != node ).ToList() : (node.Record?.Prerequisites ?? []).Select( x => (Producer: ProducerOfOutput( x.File ), File: Path.GetFullPath( x.File ), x.OrderOnly) ).ToList())
					.Where( x => !outputs.Contains( AdoptedKey( root, x.File ), StringComparer.OrdinalIgnoreCase ) ).ToList();
				var checkedReads = result.Inputs.Where( x => x.Game ).Select( x => Path.GetFullPath( x.Path ) ).ToHashSet( StringComparer.OrdinalIgnoreCase );
				checkedReads.UnionWith( children.Select( x => Path.GetFullPath( root.Resolve( x ) ) ) );
				if ( reads.Any( x => !x.OrderOnly && !checkedReads.Contains( x.File ) ) ) continue;

				// A read the output checked is one of its contents, even where its description only orders it
				reads = reads.Select( x => x.OrderOnly && checkedReads.Contains( x.File ) ? x with { OrderOnly = false } : x ).ToList();

				// Whatever else the output says it read (more than its description lists) is a read too, built first
				reads.AddRange( checkedReads.Where( x => !reads.Any( r => string.Equals( r.File, x, StringComparison.OrdinalIgnoreCase ) ) && !outputs.Contains( AdoptedKey( root, x ), StringComparer.OrdinalIgnoreCase ) ).Select( x => (ProducerOfOutput( x ), x, false) ) );
				foreach ( var producer in reads.Select( x => x.Producer ).Where( x => x is not null && x != node ) ) AddPrerequisite( node, producer );

				var prerequisites = reads.Select( x => new RecordedPrerequisite( x.File, File.Exists( x.File ) ? Hashing.File( x.File ) : "0", ReadOutput( x.Producer, x.File ), x.OrderOnly ) ).ToList();
				var record = NewRecord( node, result, outputs.ToDictionary( x => x, x => Hashing.Stamp( root.Locate( x ) ), StringComparer.OrdinalIgnoreCase ), prerequisites );

				try { root.Store.Publish( node.Source, record.Job, record, new Dictionary<string, string>(), [] ); }
				catch ( PublishFailedException ) { continue; }
				SetRecord( node, record );
				adopted.Add( node );
				report.Adopted.Add( node.Name );
				Changed( outputs.Select( root.Locate ) );
			}

			LoadFingerprints( adopted );
		}

		/// <summary>
		/// An adopted output's key: a generated child the compiler found in another mount first (a shared default
		/// texture) is the asset's own copy, as compiling it writes one (see KeepPublishedGenerated), if that's the same
		/// file. A generated name is its recipe's, not its pixels', so another copy may be older.
		/// </summary>
		string AdoptedKey( RootState root, string output )
		{
			if ( root.Key( output ) is { } key ) return key;
			if ( !Path.GetFileName( output ).Contains( ".generated.", StringComparison.OrdinalIgnoreCase ) ) return null;

			var full = Path.GetFullPath( output );
			var own = mounts.Select( x => Path.GetRelativePath( x.Path, full ).Replace( '\\', '/' ) ).FirstOrDefault( x => !Path.IsPathRooted( x ) && x != ".." && !x.StartsWith( "../" ) );
			return own is not null && root.Locate( own ) is { } mine && Hashing.File( mine ) == Hashing.File( full ) ? own : null;
		}

		/// <summary>
		/// The compiled file a described read finds: its producer's output in this build, or whatever the compiler found.
		/// </summary>
		(Node Producer, string File, bool OrderOnly) Read( PrerequisiteRead read ) => Producer( read.Source ) is { } producer
			? (producer, Path.GetFullPath( producer.Root.Resolve( producer.Output ) ), read.OrderOnly)
			: (null, read.Compiled is null ? null : Path.GetFullPath( read.Compiled ), read.OrderOnly);

		string ReadOutput( Node producer, string file ) => producer?.Output ?? request.ReadOnlyMounts
			.Select( x => Path.GetRelativePath( x.Path, file ).Replace( '\\', '/' ) )
			.FirstOrDefault( x => !Path.IsPathRooted( x ) && x != ".." && !x.StartsWith( "../" ) ) ?? "";

		/// <summary>
		/// Of a node with an output that isn't what its record says (see <see cref="OutputRebuilt"/>): something it was
		/// built from changed since, so another compile may have rebuilt it. Changed bytes with nothing else changed
		/// are damage, which the record's hash catches and a compile repairs.
		/// </summary>
		bool RebuiltOutside( Node node ) => (OwnDirty( node ) ?? ReadChanged( node, Producers( node ) )) is not null;

		/// <summary>
		/// Why its own inputs or reads' roots no longer match its record, checked again once a job has settled.
		/// </summary>
		(string Reason, List<(int Index, long Size, long Time)> InputRestamp) OwnDirtyCheck( Node node )
		{
			if ( node.Own is { } own && own.Record == node.Record && own.Settled == settled ) return (own.Reason, own.InputRestamp);
			var reason = SelfDirty( node, out var inputRestamp ) ?? Shadowed( node ) ?? LostGenerated( node );
			if ( node.RelocatingOutput is not null && node.Committed == 0 )
				reason = $"rebuilding {node.RelocatingOutput} in the asset root";
			if ( reason is not null ) inputRestamp = null;
			node.Own = (node.Record, settled, reason, inputRestamp);
			return (reason, inputRestamp);
		}

		/// <summary>
		/// A generated texture it made itself is gone. It compiles anyway, and may now declare its textures as child
		/// sources under other names, which only a fresh description finds before it compiles.
		/// </summary>
		static string LostGenerated( Node node )
		{
			var key = node.Record?.Outputs.Keys.FirstOrDefault( x => Path.GetFileName( x ).Contains( ".generated.", StringComparison.OrdinalIgnoreCase ) && node.Root.Resolve( x ) is not null && node.Root.Locate( x ) is null );
			return key is null ? null : $"{key} is missing";
		}

		string OwnDirty( Node node ) => OwnDirtyCheck( node ).Reason;

		/// <summary>
		/// An output it owns has other bytes than its record says (see <see cref="RebuiltOutside"/>).
		/// </summary>
		static bool OutputRebuilt( Node node ) => node.Record.Outputs.Any( x =>
		{
			if ( Shared( x.Key ) || node.Root.Resolve( x.Key ) is not { } path ) return false;

			var file = new FileInfo( path );
			return file.Exists && (file.Length != x.Value.Size || file.LastWriteTimeUtc.Ticks != x.Value.Time) && Hashing.File( path ) != x.Value.Hash;
		} );

		/// <summary>
		/// A record of a compile: what it read, stamped as it is now, and the outputs it published.
		/// </summary>
		AssetRecord NewRecord( Node node, CompileResult result, Dictionary<string, FileStamp> outputs, List<RecordedPrerequisite> prerequisites )
		{
			// Existing inputs as the disk spells them, so a case-sensitive disk finds them again next build
			var inputs = result.Inputs.Select( x => x.Exists ? x with { Path = DiskCase.Existing( x.Path ) } : x ).ToList();
			return NewRecord( node, result, inputs, outputs, prerequisites );
		}

		// A file a special dependency stands for (Covered) is read through it alone, so it's no input; a change to it during the
		// compile still counts, as one to an input does
		AssetRecord NewRecord( Node node, CompileResult result, List<InputFact> inputs, Dictionary<string, FileStamp> outputs, List<RecordedPrerequisite> prerequisites ) => new()
		{
			Source = node.Source,
			Job = NewJob(),
			Outputs = outputs,
			Inputs = inputs.Where( x => !x.Game ).DistinctBy( x => x.Path, StringComparer.OrdinalIgnoreCase ).Select( StampInput ).ToList(),
			ChangedWhileCompiling = node.Launched != default && inputs.Select( x => x.Path ).Concat( result.Covered ?? [] ).Any( x => File.Exists( x ) && File.GetLastWriteTimeUtc( x ) >= node.Launched ),
			Special = result.Special.Distinct().ToList(),
			Arguments = result.Arguments.Distinct().ToDictionary( x => x, x => arguments.GetValueOrDefault( x ) ),
			Prerequisites = prerequisites,
			Input = node.Root.Declared.GetValueOrDefault( node.Source )?.Bytes,
			Fingerprint = node.Root.Declared.GetValueOrDefault( node.Source )?.Fingerprint ?? 0,
		};

		/// <summary>
		/// Report each deletion as it happens, including those completed before a locked file stopped cleanup.
		/// </summary>
		bool RemoveDeferredOutputs()
		{
			var before = report.Changed.Count;
			foreach ( var root in roots )
			{
				try
				{
					foreach ( var file in root.Store.RemoveDeferredOutputs() ) Changed( [file] );
				}
				catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
				{
					report.Error = $"Could not finish deferred cleanup in {root.Def.Path}: {e.Message}";
					return false;
				}
			}

			return report.Changed.Count != before;
		}

		/// <summary>
		/// Removes what was built from sources that no longer exist. A source this build doesn't compile (a
		/// shader, a map) still exists, and its outputs stay.
		/// </summary>
		void RemoveDeletedSources( RootState root, List<AssetRecord> deleted )
		{
			foreach ( var record in deleted.Where( x => x.Input is null && !File.Exists( Path.Combine( root.Def.Path, x.Source ) ) ) )
				Remove( root, record );
		}

		/// <summary>
		/// Removes child sources no record reads what they build any more. A record that failed to build again still reads
		/// what it read before; one that never built (a first compile that failed) reads nothing.
		/// </summary>
		void RemoveUnread()
		{
			var read = roots.SelectMany( x => x.Store.All.Values ).SelectMany( x => x.Prerequisites ).Select( x => Path.GetFullPath( x.File ) ).ToHashSet( StringComparer.OrdinalIgnoreCase );
			foreach ( var root in roots )
			{
				foreach ( var record in root.Store.All.Values.Where( x => x.Input is not null && root.Declared.ContainsKey( x.Source ) ).ToList() )
				{
					if ( record.Outputs.Keys.Any( x => root.Resolve( x ) is { } path && read.Contains( Path.GetFullPath( path ) ) ) ) continue;

					// A compile that declared it and failed may have no record yet, but an output from before that uses it
					if ( declarers.TryGetValue( (root, record.Source), out var by ) && by.Any( x => x.State is State.Failed or State.Blocked && x.Root.Resolve( x.Output ) is { } output && File.Exists( output ) ) ) continue;
					Remove( root, record );
				}
			}
		}

		void Remove( RootState root, AssetRecord record )
		{
			var outputs = Unshared( root, record.Outputs.Keys, record.Source ).ToList();
			try
			{
				Changed( root.Store.Publish( record.Source, NewJob(), null, new Dictionary<string, string>(), outputs, request.BeforeCommit ) );
				report.Removed.Add( Name( root, record.Source ) );
			}
			catch ( PublishFailedException e )
			{
				report.Failed.Add( Name( root, record.Source ) );
				report.Errors[Name( root, record.Source )] = e.Message;
				report.Log.AppendLine( $"{Name( root, record.Source )}: {e.Message}" );
			}
		}

		void Changed( IEnumerable<string> paths )
		{
			var list = paths.Where( x => x is not null ).ToList();
			report.Changed.AddRange( list );
			if ( list.Count == 0 ) return;

			compiler.Published( list );
			request.Published?.Invoke( list );
		}

		static IEnumerable<string> Unshared( RootState root, IEnumerable<string> outputs, string owner ) =>
			outputs.Where( x => !Shared( x ) && !root.Store.Owners( x ).Any( o => !string.Equals( o, owner, StringComparison.OrdinalIgnoreCase ) ) ).ToList();

		/// <summary>
		/// In another output root, shared with assets of other roots (see <see cref="BuildRequest.OutputRoots"/>).
		/// </summary>
		static bool Shared( string key ) => key.Contains( ':' );

		void LoadFingerprints( IEnumerable<Node> pending )
		{
			var missing = pending.SelectMany( x => x.Record?.Special ?? [] ).Select( x => x with { Fingerprint = 0 } ).Distinct().Where( x => !fingerprints.ContainsKey( x ) ).ToList();
			if ( missing.Count == 0 ) return;

			var current = compiler.Fingerprints( missing );
			for ( var i = 0; i < missing.Count; i++ ) fingerprints[missing[i]] = current[i];
		}

		async Task Schedule()
		{
			var running = new Dictionary<Task<CompileResult>, (Node Node, CompileJob Job)>();
			try
			{
				await ScheduleUntilDone( running );
			}
			catch
			{
				// Settling a job went wrong: the compiles still running stop before the build lets go of its roots
				abort.Cancel();
				try
				{
					if ( asynchronous ) await Task.WhenAll( running.Keys );
					else Task.WaitAll( [.. running.Keys] );
				}
				catch ( Exception ) { }
				foreach ( var (_, job) in running.Values ) DeleteStaging( job.Staging );
				throw;
			}
		}

		sealed class QueuePriorityComparer : IComparer<(bool IsShader, double Estimate, long Sequence)>
		{
			public static readonly QueuePriorityComparer Instance = new();

			public int Compare( (bool IsShader, double Estimate, long Sequence) x, (bool IsShader, double Estimate, long Sequence) y )
			{
				var shader = y.IsShader.CompareTo( x.IsShader );
				if ( shader != 0 ) return shader;
				var estimate = y.Estimate.CompareTo( x.Estimate );
				if ( estimate != 0 ) return estimate;
				return x.Sequence.CompareTo( y.Sequence );
			}
		}

		async Task ScheduleUntilDone( Dictionary<Task<CompileResult>, (Node Node, CompileJob Job)> running )
		{
			var queue = new PriorityQueue<Node, (bool IsShader, double Estimate, long Sequence)>( QueuePriorityComparer.Instance );
			var newlyQueued = new List<Node>();
			long queueSequence = 0;
			void ReportProgress( Node starting = null, Node compiled = null )
			{
				if ( request.CompileProgress is null ) return;

				var active = running.Values.Select( x => x.Node );
				if ( starting is not null ) active = active.Append( starting );

				// One that runs again (its description missed a read), or that a cancel stopped, hasn't finished
				if ( compiled is { Final: false } || report.Cancelled ) compiled = null;

				// A source still waiting on what it reads compiles once that settles if it has no record, one with a record only if that changed
				var started = report.Jobs.Count + (starting is null ? 0 : 1);
				var total = started + queue.Count + waitingUnrecorded;
				var names = active.Select( x => x.Root.Def.Mod ).Distinct( StringComparer.OrdinalIgnoreCase ).Order( StringComparer.OrdinalIgnoreCase );
				var error = compiled?.State is State.Failed or State.Blocked ? report.Errors.GetValueOrDefault( compiled.Name, "" ) : null;
				request.CompileProgress( new BuildProgress( report.Jobs.Count - running.Count, total, [.. names], compiled?.Name, [.. active.Select( x => x.Name )], error ) );
			}

			while ( true )
			{
				// Producers a compile turned out to read are planned like the rest before they run
				if ( unplanned.Count > 0 ) await Plan();

				// Everything whose prerequisites are settled is current, blocked or queued; settling one can
				// make others ready, so repeat until nothing changes
				newlyQueued.Clear();
				for ( var ready = Ready(); ready.Count > 0; ready = Ready() )
				{
					static Node Blocker( Node node ) => node.Prerequisites.FirstOrDefault( p => p.State is State.Failed or State.Blocked );
					var dirty = await Dirty( ready.Where( x => Blocker( x ) is null ).ToList() );
					foreach ( var node in ready )
					{
						if ( Blocker( node ) is { } blocker )
						{
							Block( node, $"blocked by {blocker.Name}" );
							continue;
						}

						var (reason, outputRestamp, inputRestamp) = dirty[node];
						if ( reason is null )
						{
							SetState( node, State.Clean );
							if ( outputRestamp is not null || inputRestamp is not null ) Restamp( node, outputRestamp, inputRestamp );
							continue;
						}

						report.Log.AppendLine( $"{node.Name}: {reason}" );
						SetState( node, State.Queued );
						newlyQueued.Add( node );
					}
				}

				// What should take longest starts first, so it doesn't end the build alone; ties stay in name order
				foreach ( var node in newlyQueued )
					queue.Enqueue( node, (node.Kind == AssetKind.Shader, Estimate( node ), queueSequence++) );

				while ( running.Count < Math.Max( 1, request.MaxJobs ) && queue.Count > 0 && !token.IsCancellationRequested )
				{
					if ( running.Count > 0 && request.CanStartJob?.Invoke() == false ) break;

					var node = queue.Dequeue();
					SetState( node, State.Running );
					node.Started = ++clock;
					node.Launched = DateTime.UtcNow;
					ReportProgress( starting: node );
					report.Jobs.Add( node.Name );

					// A thread of its own, not the pool's, as it waits for the whole compile
					var job = Job( node, JobMode.Compile );
					var task = !asynchronous && request.MaxJobs <= 1 ? Task.FromResult( Compile( job, keep: true ) ) : Task.Factory.StartNew( () => Compile( job, keep: true ), CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default );
					running[task] = (node, job);
				}

				if ( running.Count == 0 )
				{
					if ( token.IsCancellationRequested ) { report.Cancelled = true; return; }

					var stuck = nodes.Values.Where( x => !x.Final ).ToList();
					if ( stuck.Count == 0 ) return;

					// Nothing can run: what's left waits on itself
					foreach ( var node in stuck )
						Fail( node, $"prerequisite cycle through {string.Join( ", ", node.Prerequisites.Where( p => !p.Final || p.State == State.Failed ).Select( p => p.Name ) )}", "" );
					continue;
				}

				var next = Task.WhenAny( running.Keys );
				var done = asynchronous ? await next : next.GetAwaiter().GetResult();
				var (finished, finishedJob) = running[done];
				running.Remove( done );

				settled++;
				try { Finish( finished, done.Result, finishedJob.Staging ); }
				finally { ReleaseStaging( finishedJob.Staging ); }

				request.JobFinished?.Invoke( finished.Name );
				ReportProgress( compiled: finished );
			}
		}

		/// <summary>
		/// Rough seconds a compile of each source type took on the engine's own content, for sources nothing in the
		/// build has timed yet. Sizes vary a lot within a type (a 4K sky material takes 100 s, most materials 4 s).
		/// </summary>
		static readonly Dictionary<string, double> TypicalSeconds = new( StringComparer.OrdinalIgnoreCase )
		{
			[".vmat"] = 3.9,
			[".ogg"] = 4,
			[".mp3"] = 2,
			[".vtex"] = 1.4,
			[".vmdl"] = 0.8,
			[".vanmgrph"] = 0.6,
			[".wav"] = 0.2,
		};

		Dictionary<string, double> recordedSeconds;

		/// <summary>
		/// How long a compile should take: its own last compile's time (launch to settle, so an estimate), else the
		/// average of its type's recorded times in this build, else the typical time for its type.
		/// </summary>
		double Estimate( Node node )
		{
			if ( node.Record?.Seconds > 0 ) return node.Record.Seconds;

			recordedSeconds ??= nodes.Values.Where( x => x.Record?.Seconds > 0 )
				.GroupBy( x => Path.GetExtension( x.Source ), StringComparer.OrdinalIgnoreCase )
				.ToDictionary( x => x.Key, x => x.Average( n => n.Record.Seconds ), StringComparer.OrdinalIgnoreCase );

			var type = Path.GetExtension( node.Source );
			return recordedSeconds.TryGetValue( type, out var seconds ) ? seconds : TypicalSeconds.GetValueOrDefault( type, 1 );
		}

		List<Node> Ready()
		{
			if ( readyCandidates.Count == 0 ) return [];

			var ready = new List<Node>( readyCandidates.Count );
			foreach ( var node in readyCandidates )
			{
				node.InReadyCandidates = false;
				if ( node.State == State.Waiting && node.UnsettledPrerequisites == 0 )
					ready.Add( node );
			}

			readyCandidates.Clear();
			ready.Sort( static ( a, b ) => StringComparer.OrdinalIgnoreCase.Compare( a.Name, b.Name ) );
			return ready;
		}

		CompileJob Job( Node node, JobMode mode )
		{
			// Short: compiled paths under it have to fit the native MAX_PATH. Unique while the root is locked.
			// Reused once free: native keeps every staging path a job mounts for good, in a table of 65535.
			var slot = freeStaging.TryTake( out var free ) ? free : Interlocked.Increment( ref jobs );
			var staging = Path.Combine( node.Root.Def.StateDirectory, "staging", $"{slot:x}" );
			Directory.CreateDirectory( staging );
			var source = Path.Combine( node.Root.Def.Path, node.Source );
			if ( !node.Root.Declared.TryGetValue( node.Source, out var child ) ) return new CompileJob( node.Root.Def, mounts, source, staging, request.CompilerArgs, mode );

			// Beside staging, which holds only outputs; it goes with it
			File.WriteAllBytes( staging + ".input", child.Bytes );
			return new CompileJob( node.Root.Def, mounts, source, staging, request.CompilerArgs, mode, new JobInput( staging + ".input", child.Fingerprint ) );
		}

		/// <summary>
		/// Runs a compile; a compiler that throws fails the job rather than the build. Unless kept, the
		/// staging directory goes when it's done.
		/// </summary>
		CompileResult Compile( CompileJob job, bool keep = false )
		{
			var time = Stopwatch.StartNew();
			try { return compiler.Compile( job, abort.Token ); }
			catch ( Exception e ) { return new CompileResult( false, e.ToString(), [], [], [], [], [] ); }
			finally
			{
				if ( !keep ) ReleaseStaging( job.Staging );

				var key = $"{Path.GetExtension( job.Source ).ToLowerInvariant()} {job.Mode.ToString().ToLowerInvariant()}";
				lock ( report.JobTime )
				{
					var (jobs, total) = report.JobTime.GetValueOrDefault( key );
					report.JobTime[key] = (jobs + 1, total + time.Elapsed);
				}
			}
		}

		Task<List<CompileResult>> RunJobs( List<Node> items, Func<Node, CompileResult> run ) =>
			asynchronous && items.Count > 0 ? Task.Run( () => ForEach( items, run ) ) : Task.FromResult( ForEach( items, run ) );

		List<CompileResult> ForEach( List<Node> items, Func<Node, CompileResult> run )
		{
			var results = new CompileResult[items.Count];
			void One( int i ) => results[i] = token.IsCancellationRequested ? new CompileResult( false, "cancelled", [], [], [], [], [] ) : run( items[i] );

			if ( request.MaxJobs <= 1 ) for ( var i = 0; i < items.Count; i++ ) One( i );
			// One at a time: ranges handed out in chunks queue slow neighbours (the citizen models) behind each other
			else Parallel.ForEach( Partitioner.Create( Enumerable.Range( 0, items.Count ), EnumerablePartitionerOptions.NoBuffering ), new ParallelOptions { MaxDegreeOfParallelism = request.MaxJobs }, One );
			return results.ToList();
		}

		void Finish( Node node, CompileResult result, string staging )
		{
			if ( token.IsCancellationRequested )
			{
				SetState( node, State.Failed );
				report.Cancelled = true;
				return;
			}

			var root = node.Root;
			if ( !Declare( node, result ) ) return;
			var reads = Reads( node, result, result.Outputs.Select( x => root.OutputKey( x, staging ) ).ToHashSet( StringComparer.OrdinalIgnoreCase ), file => File.Exists( file ) ? Hashing.File( file ) : "0" );

			// Read something not yet built this run: its description missed it. Build it first and rerun,
			// once; a compile that misses twice fails rather than loop.
			var late = reads.Where( x => x.Node is not null && (!x.Node.Final || x.Node.Committed > node.Started) ).Select( x => x.Node ).ToList();
			if ( late.Count > 0 )
			{
				report.Log.AppendLine( $"{node.Name}: read {string.Join( ", ", late.Select( x => x.Name ) )}, which its description didn't list" );
				if ( node.Misses++ > 0 ) { Fail( node, "described wrongly twice", result.Log ); return; }

				foreach ( var prerequisite in late ) AddPrerequisite( node, prerequisite );
				SetState( node, State.Waiting );
				report.DescribeMisses++;
				return;
			}

			if ( Misread( node, result ) is { } shadowed ) { Fail( node, shadowed, result.Log ); return; }

			var blocker = reads.FirstOrDefault( x => x.Node?.State is State.Failed or State.Blocked ).Node;
			if ( blocker is not null ) { Block( node, $"read {blocker.Name}, which failed" ); return; }

			if ( result.Success ) KeepPublishedGenerated( node, result, staging );
			var error = result.Success ? Validate( node, result, staging ) : "compile failed";
			if ( error is not null ) { Fail( node, error, result.Log ); return; }

			var staged = result.Outputs.DistinctBy( x => root.OutputKey( x, staging ), StringComparer.OrdinalIgnoreCase ).ToDictionary( x => root.OutputKey( x, staging ), x => x, StringComparer.OrdinalIgnoreCase );
			var record = NewRecord( node, result, staged.ToDictionary( x => x.Key, x => Hashing.Stamp( x.Value ), StringComparer.OrdinalIgnoreCase ), reads.Select( x => x.Recorded ).ToList() );
			record.Seconds = Math.Round( (DateTime.UtcNow - node.Launched).TotalSeconds, 2 );

			var obsolete = node.Record is null ? [] : Unshared( root, node.Record.Outputs.Keys.Where( x => !staged.ContainsKey( x ) ), node.Source );
			try { Changed( root.Store.Publish( node.Source, record.Job, record, staged, obsolete, request.BeforeCommit ) ); }
			catch ( PublishFailedException e ) { Fail( node, e.Message, "" ); return; }

			SetRecord( node, record );
			node.Committed = ++clock;
			SetState( node, State.Committed );
		}

		void Fail( Node node, string error, string log )
		{
			SetState( node, State.Failed );
			report.Failed.Add( node.Name );
			report.Errors[node.Name] = $"{error}\n{log}".TrimEnd();
			report.Log.AppendLine( $"{node.Name}: {error}\n{log}" );
		}

		void Block( Node node, string error )
		{
			SetState( node, State.Blocked );
			report.Blocked.Add( node.Name );
			report.Errors[node.Name] = error;
			report.Log.AppendLine( $"{node.Name}: {error}" );
		}

		/// <summary>
		/// The compiled outputs a compile read, with their producer in the build if there is one and the
		/// hash of the file that was there to read. Its own outputs (by key) don't count.
		/// </summary>
		List<(Node Node, RecordedPrerequisite Recorded)> Reads( Node node, CompileResult result, HashSet<string> own, Func<string, string> hashOf )
		{
			var reads = new List<(Node, RecordedPrerequisite)>();
			// Order only if every read of it was
			foreach ( var read in result.Prerequisites.GroupBy( x => x.Source, StringComparer.OrdinalIgnoreCase ).Select( x => x.First() with { OrderOnly = x.All( r => r.OrderOnly ) } ) )
			{
				var producer = Producer( read.Source );
				if ( producer == node ) continue;

				var file = Path.GetFullPath( producer is not null ? producer.Root.Resolve( producer.Output ) : read.Compiled ?? read.Source + "_c" );
				if ( node.Root.Key( file ) is { } key && own.Contains( key ) ) continue;

				reads.Add( (producer, new RecordedPrerequisite( file, hashOf( file ), ReadOutput( producer, file ), read.OrderOnly )) );
			}
			return reads;
		}

		/// <summary>
		/// Why a compile's reads can't be trusted: what it read wasn't what the producer publishes, but a same-named
		/// file from another mount. Null if they can.
		/// </summary>
		string Misread( Node node, CompileResult result )
		{
			var shadowed = result.Prerequisites.FirstOrDefault( x => x.Compiled is not null && Producer( x.Source ) is { } p && p != node && !string.Equals( Path.GetFullPath( x.Compiled ), p.Root.Resolve( p.Output ), StringComparison.OrdinalIgnoreCase ) );
			return shadowed is null ? null : $"read {shadowed.Compiled} instead of what {Producer( shadowed.Source ).Name} builds";
		}

		// Generated children are named after their recipe; GPU compression isn't bit exact, so keep a current owner's copy
		void KeepPublishedGenerated( Node node, CompileResult result, string staging )
		{
			var root = node.Root;
			foreach ( var output in result.Outputs )
			{
				var rel = root.OutputKey( output, staging );
				if ( rel is null || Shared( rel ) || !Path.GetFileName( rel ).Contains( ".generated.", StringComparison.OrdinalIgnoreCase ) ) continue;
				if ( root.Resolve( rel ) is not { } published || !File.Exists( published ) ) continue;

				var hash = Hashing.File( published );
				var current = root.Store.Owners( rel ).Any( owner => !string.Equals( owner, node.Source, StringComparison.OrdinalIgnoreCase )
					&& nodes.TryGetValue( (root, owner), out var other ) && other.State is State.Committed or State.Clean
					&& root.Store.All[owner].Outputs[rel].Hash == hash );
				if ( current ) File.Copy( published, output, true );
			}
		}

		/// <summary>
		/// Checks a successful compile before anything is published: it wrote only where its root's assets
		/// write, produced its primary output, and agrees with other owners of any output.
		/// </summary>
		string Validate( Node node, CompileResult result, string staging )
		{
			var root = node.Root;
			var declared = result.Outputs.Select( Path.GetFullPath ).ToHashSet( StringComparer.OrdinalIgnoreCase );

			var foreign = Directory.EnumerateFiles( staging, "*", SearchOption.AllDirectories ).Where( x => root.OutputKey( x, staging ) is null || !declared.Contains( Path.GetFullPath( x ) ) ).ToList();
			if ( foreign.Count > 0 ) return $"wrote files it doesn't own: {string.Join( ", ", foreign )}";
			if ( !declared.Any( x => string.Equals( root.OutputKey( x, staging ), node.Output, StringComparison.OrdinalIgnoreCase ) ) ) return $"didn't write {node.Output}";

			foreach ( var output in declared )
			{
				var rel = root.OutputKey( output, staging );
				if ( Shared( rel ) ) continue;

				foreach ( var owner in root.Store.Owners( rel ).Where( x => !string.Equals( x, node.Source, StringComparison.OrdinalIgnoreCase ) ) )
				{
					// An owner still to build this run will compare against this; one outside it goes stale and rebuilds next time
					if ( nodes.TryGetValue( (root, owner), out var other ) && (other.State is State.Committed or State.Clean) && root.Store.All[owner].Outputs[rel].Hash != Hashing.File( output ) )
						return $"{rel} is also built by {owner}, with different contents";
				}
			}

			return null;
		}

		/// <summary>
		/// Why a node's own inputs, compiler or settings no longer match its record, or null, with verified new stamps
		/// for inputs whose time moved without changing bytes.
		/// </summary>
		string SelfDirty( Node node, out List<(int Index, long Size, long Time)> inputRestamp )
		{
			inputRestamp = null;
			var record = node.Record;
			if ( record is null ) return "never built";
			if ( record.ChangedWhileCompiling ) return "an input changed while it compiled";

			// Built from a file and now declared, or the other way round, or declared as another child under its name
			var declared = node.Root.Declared.GetValueOrDefault( node.Source );
			if ( (record.Input is not null) != (declared is not null) ) return declared is null ? "is a file now" : "is a declared child now";
			if ( declared is not null && declared.Fingerprint != record.Fingerprint ) return "declared differently";

			for ( var i = 0; i < record.Inputs.Count; i++ )
			{
				var input = record.Inputs[i];
				var file = new FileInfo( input.Path );
				if ( file.Exists != input.Exists ) return $"{input.Path} {(file.Exists ? "appeared" : "is gone")}";
				if ( file.Exists && (file.Length != input.Size || file.LastWriteTimeUtc.Ticks != input.Time) )
				{
					var sizeBefore = file.Length;
					var timeBefore = file.LastWriteTimeUtc.Ticks;
					if ( Hashing.Checksum( file.FullName ) != input.Checksum ) return $"{input.Path} changed";

					var after = new FileInfo( file.FullName );
					if ( after.Exists && after.Length == sizeBefore && after.LastWriteTimeUtc.Ticks == timeBefore )
						(inputRestamp ??= []).Add( (i, sizeBefore, timeBefore) );
				}
			}

			foreach ( var dependency in record.Special )
			{
				if ( fingerprints.GetValueOrDefault( dependency with { Fingerprint = 0 } ) != dependency.Fingerprint ) return $"{dependency.Name} changed";
			}

			foreach ( var (name, value) in record.Arguments )
			{
				if ( arguments.GetValueOrDefault( name ) != value ) return $"-{name} changed";
			}

			return null;
		}

		/// <summary>
		/// Why what a node read last time may no longer be what it would read: the output it read now comes
		/// from another root, because a root mounted later shadows it or the root it came from isn't part of
		/// this build (another project's). Null if every read still resolves to the file that was read.
		/// </summary>
		string Shadowed( Node node )
		{
			foreach ( var prerequisite in node.Record?.Prerequisites ?? [] )
			{
				// Older records only have the file: one outside every root here can't be checked, so read again
				var output = prerequisite.Output ?? roots.Select( x => x.InRoot( prerequisite.File ) ).FirstOrDefault( x => x is not null );
				if ( output is null ) return $"{prerequisite.File} is outside every root of this build";
				if ( output.Length == 0 ) continue;

				// A child source's output is in its declarer's root, whatever the mounts find first
				if ( node.Root.InRoot( prerequisite.File ) is { } key && node.Root.SourceOf.TryGetValue( key, out var producer ) && node.Root.Declared.ContainsKey( producer ) ) continue;

				var resolved = roots.LastOrDefault( x => x.SourceOf.ContainsKey( output ) )?.Resolve( output )
					?? mounts.Reverse().Select( x => Path.GetFullPath( Path.Combine( x.Path, output ) ) ).FirstOrDefault( File.Exists );
				if ( !string.Equals( resolved, Path.GetFullPath( prerequisite.File ), StringComparison.OrdinalIgnoreCase ) ) return $"{output} now resolves to {resolved ?? "nothing"}";
			}
			return null;
		}

		/// <summary>
		/// Why each node must compile, or null where its record still holds, with the new stamps of outputs and inputs
		/// whose bytes are still what it records (a copy or a checkout moved their time). The producers of what they read
		/// are found between the checks, as finding one adds it.
		/// </summary>
		async Task<Dictionary<Node, (string Reason, List<(string Key, FileStamp Stamp)> Outputs, List<(int Index, long Size, long Time)> Inputs)>> Dirty( List<Node> nodes )
		{
			var own = await CheckAll( nodes, node =>
			{
				if ( request.Force && node.Committed == 0 ) return ("forced", (List<(string, FileStamp)>)null, (List<(int, long, long)>)null);
				var (reason, inputRestamp) = OwnDirtyCheck( node );
				if ( reason is not null ) return (reason, null, null);
				var (outReason, outRestamp) = ChangedOutput( node );
				return (outReason, outRestamp, outReason is null ? inputRestamp : null);
			} );
			var current = nodes.Where( x => own[x].Item1 is null ).ToList();
			var producers = current.ToDictionary( x => x, Producers );
			var reads = await CheckAll( current, x => ReadChanged( x, producers[x] ) );
			return nodes.ToDictionary( x => x, x => own[x].Item1 is null && reads[x] is { } reason ? (reason, null, null) : own[x] );
		}

		/// <summary>
		/// Why an output it owns isn't what its record says, or null, with the new stamps of those whose bytes are.
		/// </summary>
		static (string Reason, List<(string Key, FileStamp Stamp)> Restamp) ChangedOutput( Node node )
		{
			List<(string Key, FileStamp Stamp)> restamp = null;
			foreach ( var (key, stamp) in node.Record.Outputs )
			{
				// An output in a root this build doesn't mount can't be checked or rebuilt here
				if ( node.Root.Resolve( key ) is not { } path ) continue;

				if ( node.Root.Locate( key ) is null ) return ($"{key} is missing", null);
				if ( Shared( key ) ) continue;

				var file = new FileInfo( path );
				if ( file.Length == stamp.Size && file.LastWriteTimeUtc.Ticks == stamp.Time ) continue;
				var sizeBefore = file.Length;
				var timeBefore = file.LastWriteTimeUtc.Ticks;
				if ( Hashing.File( file.FullName ) != stamp.Hash ) return ($"{key} was modified", null);
				var after = new FileInfo( file.FullName );
				if ( after.Exists && after.Length == sizeBefore && after.LastWriteTimeUtc.Ticks == timeBefore )
					(restamp ??= []).Add( (key, stamp with { Size = sizeBefore, Time = timeBefore }) );
			}

			return (null, restamp);
		}

		/// <summary>
		/// A current node's record with its outputs' and inputs' new stamps, so they aren't hashed again next build.
		/// Nothing moves; a record that can't be written is only hashed again.
		/// </summary>
		static void Restamp( Node node, List<(string Key, FileStamp Stamp)> outputRestamp, List<(int Index, long Size, long Time)> inputRestamp )
		{
			if ( outputRestamp is not null )
			{
				foreach ( var (key, stamp) in outputRestamp ) node.Record.Outputs[key] = stamp;
			}
			if ( inputRestamp is not null )
			{
				foreach ( var (index, size, time) in inputRestamp )
					node.Record.Inputs[index] = node.Record.Inputs[index] with { Size = size, Time = time };
			}
			try { node.Root.Store.Rewrite( node.Source, node.Record ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { }
		}

		/// <summary>
		/// Checks each node at once. Each file it checks is a file system call (~0.5 ms behind an antivirus filter, tens of
		/// thousands a build), so they run on worker threads, off the caller's (the editor's) when the build is
		/// asynchronous. A check reads the disk, the records and the graph, and changes none of them.
		/// </summary>
		async Task<Dictionary<Node, T>> CheckAll<T>( List<Node> nodes, Func<Node, T> check )
		{
			var results = new T[nodes.Count];
			void All()
			{
				// A check that throws fails the build as it did when they ran one at a time
				try { Parallel.For( 0, nodes.Count, i => results[i] = check( nodes[i] ) ); }
				catch ( AggregateException e ) { ExceptionDispatchInfo.Throw( e.InnerExceptions[0] ); }
			}

			if ( asynchronous ) await Task.Run( All );
			else All();
			return nodes.Select( ( x, i ) => (x, i) ).ToDictionary( x => x.x, x => results[x.i] );
		}

		/// <summary>
		/// The node that publishes each compiled file a node read, by its record (null for an order-only read).
		/// </summary>
		List<Node> Producers( Node node ) => node.Record.Prerequisites.Select( x => x.OrderOnly ? null : ProducerOfOutput( x.File ) ).ToList();

		/// <summary>
		/// Why a compiled file a node read is no longer what it read, or null.
		/// </summary>
		string ReadChanged( Node node, List<Node> producers )
		{
			for ( var i = 0; i < node.Record.Prerequisites.Count; i++ )
			{
				var prerequisite = node.Record.Prerequisites[i];
				var file = new FileInfo( prerequisite.File );
				if ( prerequisite.OrderOnly )
				{
					if ( file.Exists != (prerequisite.Hash != "0") ) return $"{prerequisite.File} {(file.Exists ? "appeared" : "is gone")}";
					continue;
				}

				var producer = producers[i];
				var stamp = producer?.Record?.Outputs.GetValueOrDefault( producer.Output );
				// The producer already records these bytes. Reuse that hash only while the file still matches
				// its stamp; external edits and reads without a producer still check the actual contents.
				var current = !file.Exists ? "0" : stamp is not null && file.Length == stamp.Size && file.LastWriteTimeUtc.Ticks == stamp.Time
					? stamp.Hash : Hashing.File( prerequisite.File );
				if ( current != prerequisite.Hash ) return $"{prerequisite.File} changed";
			}

			return null;
		}

		/// <summary>
		/// Size and time to skip hashing next time, if the file is still what the compile saw.
		/// </summary>
		static InputStamp StampInput( InputFact input )
		{
			var file = new FileInfo( input.Path );
			var current = file.Exists && input.Exists && Hashing.Checksum( file.FullName ) == input.Checksum;
			return new InputStamp( input.Path, input.Exists, input.Checksum, current ? file.Length : -1, current ? file.LastWriteTimeUtc.Ticks : -1 );
		}

		static string NewJob() => Guid.NewGuid().ToString( "N" );

		/// <summary>
		/// Staging is scratch: something briefly holding a file there (a scanner, a closing process) leaves it
		/// for the next build to clear, rather than failing this one.
		/// </summary>
		static void DeleteStaging( string dir )
		{
			try { if ( Directory.Exists( dir ) ) Directory.Delete( dir, true ); }
			catch ( IOException ) { }
			catch ( UnauthorizedAccessException ) { }

			try { File.Delete( dir + ".input" ); }
			catch ( IOException ) { }
			catch ( UnauthorizedAccessException ) { }
		}

		void ReleaseStaging( string dir )
		{
			DeleteStaging( dir );
			if ( !Directory.Exists( dir ) && !File.Exists( dir + ".input" ) ) freeStaging.Add( Convert.ToInt32( Path.GetFileName( dir ), 16 ) );
		}

		sealed class NodeKey : IEqualityComparer<(RootState Root, string Source)>
		{
			public bool Equals( (RootState Root, string Source) a, (RootState Root, string Source) b ) => a.Root == b.Root && string.Equals( a.Source, b.Source, StringComparison.OrdinalIgnoreCase );
			public int GetHashCode( (RootState Root, string Source) x ) => HashCode.Combine( x.Root, StringComparer.OrdinalIgnoreCase.GetHashCode( x.Source ) );
		}
	}

	/// <summary>
	/// "-name value" pairs; a bare "-flag" has an empty value.
	/// </summary>
	static Dictionary<string, string> ParseArguments( IReadOnlyList<string> args )
	{
		var parsed = new Dictionary<string, string>( StringComparer.OrdinalIgnoreCase );
		for ( var i = 0; i < args.Count; i++ )
		{
			if ( !args[i].StartsWith( '-' ) ) continue;
			var hasValue = i + 1 < args.Count && !args[i + 1].StartsWith( '-' );
			parsed[args[i][1..]] = hasValue ? args[++i] : "";
		}
		return parsed;
	}
}
