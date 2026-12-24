using System.Threading;

namespace Sandbox;

class AsyncResourceLoader : IResourceLoader
{
	static readonly HashSet<HResourceManifest> liveManifests = new();
	static int engineGeneration;

	readonly int generation;
	HResourceManifest manifest;

	bool HasLiveManifest => manifest.IsValid && generation == Volatile.Read( ref engineGeneration );

	AsyncResourceLoader( HResourceManifest manifest )
	{
		this.manifest = manifest;
		generation = engineGeneration;
		liveManifests.Add( manifest );
	}

	~AsyncResourceLoader()
	{
		if ( HasLiveManifest )
		{
			MainThread.QueueDispose( this );
		}
	}

	public async Task WaitForLoad( CancellationToken token = default )
	{
		while ( HasLiveManifest && !NativeEngine.g_pResourceSystem.IsShuttingDown() && !NativeEngine.g_pResourceSystem.IsManifestLoaded( manifest ) )
		{
			await Task.Yield();
			token.ThrowIfCancellationRequested();
		}
	}

	public void Dispose()
	{
		if ( HasLiveManifest )
		{
			ThreadSafe.AssertIsMainThread();
			if ( liveManifests.Remove( manifest ) && !NativeEngine.g_pResourceSystem.IsShuttingDown() )
				NativeEngine.g_pResourceSystem.DestroyResourceManifest( manifest );
		}

		manifest = default;
		GC.SuppressFinalize( this );
	}

	internal static void Shutdown()
	{
		ThreadSafe.AssertIsMainThread();

		// A loader or its queued disposal can survive a restart. Release its native references
		// while the resource system still owns them, and invalidate every loader from this run.
		Interlocked.Increment( ref engineGeneration );
		foreach ( var manifest in liveManifests )
		{
			NativeEngine.g_pResourceSystem.DestroyResourceManifest( manifest );
		}

		liveManifests.Clear();
	}

	public static AsyncResourceLoader Load( string filename )
	{
		ThreadSafe.AssertIsMainThread();
		if ( Application.IsShuttingDown || NativeEngine.g_pResourceSystem.IsShuttingDown() )
			return default;
		var manifest = NativeEngine.g_pResourceSystem.LoadResourceInManifest( filename );
		if ( manifest.IsNull ) return default;
		return new AsyncResourceLoader( manifest );
	}
}
