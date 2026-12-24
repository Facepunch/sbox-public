namespace Sandbox;

/// <summary>
/// Tracks the visible loading screen and its current work.
/// </summary>
public static class LoadingScreen
{
	private static volatile bool _loading;
	static Action<bool> _afterSceneLoad;

	public static bool IsVisible
	{
		get => _loading;
		set
		{
			Action<bool> afterSceneLoad;
			lock ( ShaderLock )
			{
				if ( _loading == value && !_closing ) return;
				if ( !value && _shaderJobs > 0 )
				{
					// Stop admitting jobs immediately. Native compiles cannot be interrupted.
					// Leave the screen up and keep pumping frames until the last one returns.
					_closing = true;
					return;
				}

				_changes++;
				_loading = value;
				_closing = false;
				afterSceneLoad = _afterSceneLoad;
				_afterSceneLoad = null;
			}
			_shown = 0;
			TextureWebStreaming.UpdateDownloadState();

			// Each load's downloads are its own
			_downloads.Clear();

			// And so's its progress - kept while the last one's screen fades out full, gone as the next one's shown
			if ( value )
				LoadProgress.Forget();

			if ( !value )
			{
				Progress = null;
				StepFraction = null;
				IsWaiting = false;
				Package = null;
				LoadProgress.Stop();
				Navigation.NavMesh.LoadEnded();

				// The last loading frame is still on screen. Finish compaction before audio and gameplay resume.
				afterSceneLoad?.Invoke( true );
				_hidden = 0;
			}

			Audio.AudioEngine.SetLoading( value );
		}
	}

	// The scene is ready, but its first frames and shader updates can still own loading resources.
	// Tell cleanup whether a loading screen covers its pause. Screenless loads must not block.
	internal static void SceneLoaded( Action<bool> cleanup )
	{
		lock ( ShaderLock )
		{
			if ( IsVisible )
			{
				LoadProgress.Complete();
				_afterSceneLoad = cleanup;
				return;
			}
		}

		cleanup( false );
	}

	static readonly object ShaderLock = new();
	static volatile bool _closing;
	static int _shaderJobs;

	/// <summary>Only active package conversions appear on the loading screen.</summary>
	public static string ShaderStatus => System.Threading.Volatile.Read( ref _shaderJobs ) > 0 ? "Updating outdated shaders" : null;

	internal static bool CanCompileShaders( int screen ) => _loading && !_closing && Changes == screen;

	// Admission and closing share a lock so the screen cannot disappear between the check and native work.
	internal static IDisposable BeginShaderUpdate( int screen )
	{
		lock ( ShaderLock )
		{
			if ( !CanCompileShaders( screen ) ) return null;
			_shaderJobs++;
			return new ShaderJob();
		}
	}

	sealed class ShaderJob : IDisposable
	{
		bool disposed;

		public void Dispose()
		{
			lock ( ShaderLock )
			{
				if ( disposed ) return;
				disposed = true;
				if ( --_shaderJobs != 0 || !_closing ) return;
			}

			MainThread.Queue( () =>
			{
				// A new load might already own the screen.
				if ( _closing ) IsVisible = false;
			} );
		}
	}

	/// <summary>
	/// Counts the screen being shown and hidden, so a collection queued as it went away is dropped if it came back.
	/// </summary>
	static volatile int _changes;

	/// <summary>How many times the screen has been shown or hidden, so what waits to hide it knows whether something else has.</summary>
	internal static int Changes => _changes;

	/// <summary>Seconds since a loading screen last went: what a load left to finish (envmap bounces) gets more time a frame just after.</summary>
	internal static float SinceHidden => _hidden;

	static RealTimeSince _hidden = 1e6f;

	/// <summary>
	/// The game being loaded, once it's been looked up - so the loading screen can show its name, its
	/// art and what's new in it. Null before then, and when what's loading isn't a game.
	/// Cleared when the loading screen is hidden.
	/// </summary>
	public static Package Package
	{
		get => _package;
		internal set
		{
			// The game's art comes in when it's known
			if ( _package is null && value is not null ) _shown = 0;
			_package = value;
		}
	}

	static Package _package;
	static RealTimeSince _shown;

	/// <summary>
	/// Show the running game's art and name - the screen loses them each time it hides, so a load within the game
	/// (changing scene) puts them back.
	/// </summary>
	internal static void ShowGame()
	{
		if ( Application.GamePackage is not { } game ) return;

		Media = game.LoadingScreen.MediaUrl;
		Package = game;
	}

	/// <summary>
	/// How long the loading screen and the game's art take to come in, matching the menu's loading overlay.
	/// </summary>
	const float IntroSeconds = 0.6f;

	/// <summary>
	/// Waits until the loading screen and the game's art have come in. Loading blocks the main thread in chunks, which
	/// would stutter them.
	/// </summary>
	internal static async Task WaitForIntro( System.Threading.CancellationToken token = default )
	{
		var remaining = IntroSeconds - _shown;
		if ( !IsVisible || remaining <= 0 ) return;

		try { await Task.Delay( TimeSpan.FromSeconds( remaining ), token ); }
		catch ( OperationCanceledException ) { }
	}

	/// <summary>
	/// Show the loading screen as if it's already come in, so <see cref="WaitForIntro"/> doesn't wait.
	/// </summary>
	internal static void SkipIntro()
	{
		IsVisible = true;
		_shown = IntroSeconds;
	}

	/// <summary>
	/// A title to show
	/// </summary>
	public static string Title { get; set; } = "Loading..";

	/// <summary>
	/// A subtitle to show
	/// </summary>
	public static string Subtitle { get; set; } = "";

	/// <summary>
	/// A snapshot of the current download's progress, or null when progress is unavailable.
	/// Cleared when the loading screen is hidden.
	/// </summary>
	public static Menu.LoadingProgress? Progress { get; internal set; }

	/// <summary>
	/// How far through the step in <see cref="Title"/> it is, 0 to 1, for a bar while nothing's downloading - like
	/// updating a package's shaders. Null when the step can't say. Cleared when the loading screen is hidden.
	/// </summary>
	public static double? StepFraction
	{
		get => double.IsNaN( _stepFraction ) ? null : _stepFraction;
		// Set from compile threads; a double is written in one go, a double? isn't
		internal set => _stepFraction = value ?? double.NaN;
	}

	static double _stepFraction = double.NaN;

	/// <summary>
	/// The server lets us wait before it decides whether we get in, like in a queue. <see cref="Title"/> says for what.
	/// Cleared when the loading screen is hidden.
	/// </summary>
	public static bool IsWaiting { get; internal set; }

	/// <summary>
	/// How far the whole load is, 0 to 1, across all its stages - for a bar that keeps moving once the downloads are done.
	/// Null while <see cref="IsWaiting"/>, which says nothing of how far it is.
	/// </summary>
	public static double? LoadFraction => IsWaiting ? null : LoadProgress.Completed ? 1 : LoadProgress.Running ? LoadProgress.Fraction : null;

	/// <summary>
	/// The downloads are all done: anything still waiting in <see cref="Downloads"/> was sized up in advance but turned
	/// out not to need fetching, and would otherwise hold the bar where it was.
	/// </summary>
	internal static void CompleteDownloads()
	{
		ThreadSafe.AssertIsMainThread();

		foreach ( var download in _downloads )
		{
			if ( download.IsComplete ) continue;
			download.IsComplete = true;
			download.Mbps = 0;
		}
	}

	/// <summary>
	/// Every package downloaded for the load under way, in the order they became known - for one bar
	/// across all of them, rather than <see cref="Progress"/>'s one download at a time. Packages known in
	/// advance (a server's, the game and its map) are added with their sizes before anything starts
	/// downloading; anything found later is added as it starts. Cleared when the loading screen's shown
	/// or hidden.
	/// </summary>
	public static IReadOnlyList<Menu.LoadingDownload> Downloads => _downloads;

	static readonly List<Menu.LoadingDownload> _downloads = new();

	/// <summary>
	/// The download for a package, added if it isn't there yet. Null while the loading screen's hidden -
	/// a running game downloading things isn't a load. Main thread only, like everything that touches the
	/// list - downloads update it from their main thread loop, the loading screen reads it each frame.
	/// </summary>
	internal static Menu.LoadingDownload TrackDownload( string ident, string title )
	{
		ThreadSafe.AssertIsMainThread();

		if ( !IsVisible || string.IsNullOrEmpty( ident ) )
			return null;

		var download = _downloads.FirstOrDefault( x => string.Equals( x.Ident, ident, StringComparison.OrdinalIgnoreCase ) );
		if ( download is null )
		{
			download = new Menu.LoadingDownload { Ident = ident, Title = title };
			_downloads.Add( download );
		}
		else if ( !string.IsNullOrEmpty( title ) )
		{
			download.Title = title;
		}

		return download;
	}

	/// <summary>
	/// Make room for packages about to be downloaded - each looked up and checked against the download
	/// cache, in parallel, so <see cref="Downloads"/> knows the whole of it before the first byte comes
	/// down. Ones that aren't packages, or are local, are skipped. With <paramref name="withReferences"/>,
	/// everything they reference too, and everything that references - what installing them pulls in
	/// (the cloud assets a game uses), less anything already installed. Package info
	/// and manifests only; nothing's downloaded. Waits at most <see cref="ReserveWait"/>.
	/// </summary>
	internal static async Task ReserveDownloads( IEnumerable<string> idents, System.Threading.CancellationToken token = default, bool withReferences = false )
	{
		if ( !IsVisible ) return;

		var seen = new HashSet<string>( StringComparer.OrdinalIgnoreCase );
		bool Unseen( string ident ) { lock ( seen ) return seen.Add( ident ); }

		static bool IsPackage( string ident ) => !string.IsNullOrWhiteSpace( ident ) && !ident.StartsWith( "local.", StringComparison.OrdinalIgnoreCase );

		async Task Reserve( string ident )
		{
			try
			{
				var package = await Package.Fetch( ident, false );
				if ( package is null || token.IsCancellationRequested ) return;

				// What it pulls in, sized alongside it rather than after
				var references = withReferences
					? package.EnumerateInstallDependencies()
						.Where( x => IsPackage( x ) && PackageManager.Find( x ) is null && Unseen( x ) )
						.Select( Reserve )
						.ToList()
					: new List<Task>();

				if ( package.IsRemote )
				{
					var size = await package.GetDownloadSizeAsync( token: token );
					if ( token.IsCancellationRequested ) return;

					var download = size < 0 ? null : TrackDownload( package.FullIdent, package.Title );
					if ( download is not null && !download.IsComplete && !download.IsDownloading )
					{
						download.TotalSize = size;
						download.IsComplete = size == 0;
					}
				}

				await Task.WhenAll( references );
			}
			catch ( OperationCanceledException ) { }
			catch ( Exception e )
			{
				Log.Warning( e, $"Couldn't size up {ident}'s download: {e.Message}" );
			}
		}

		// A server can list thousands of packages. Leave room for the installs that share these requests.
		var sizing = idents.TakeWhile( _ => !token.IsCancellationRequested )
			.Where( x => IsPackage( x ) && Unseen( x ) )
			.ForEachTaskAsync( Reserve, maxRunning: 16 );
		try
		{
			await sizing.WaitAsync( ReserveWait, token );
		}
		catch ( TimeoutException )
		{
			Log.Info( $"Sizing up the downloads took over {ReserveWait.TotalSeconds:0} s; going on without it" );
		}

		token.ThrowIfCancellationRequested();
	}

	/// <summary>
	/// The longest <see cref="ReserveDownloads"/> holds what waits on it (a join installing the server's packages): the sizes
	/// only fill the loading bar, and a package lookup the backend never answers would hold the join for the request's whole
	/// timeout. Lookups that answer later still size the bar, for downloads that haven't started.
	/// </summary>
	static readonly TimeSpan ReserveWait = TimeSpan.FromSeconds( 5 );

	/// <summary>
	/// A URL or filepath to show as the background image.
	/// </summary>
	public static string Media { get; set; }

	/// <summary>
	/// A list of tasks that are currently being awaited during loading.
	/// </summary>
	public static List<LoadingContext> Tasks { get; } = [];

	/// <summary>
	/// Called by the scene system to tell us about the loading tasks
	/// </summary>
	internal static void UpdateLoadingTasks( List<LoadingContext> incoming )
	{
		Tasks.Clear();

		if ( incoming.Count > 0 )
		{
			Tasks.AddRange( incoming );
		}
	}

}
