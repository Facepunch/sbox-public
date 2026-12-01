using Sandbox.Diagnostics;
using System;
using System.Diagnostics;
using System.Globalization;
using System.Threading;

public sealed class BenchmarkRunner : Component
{
	[Property] List<SceneFile> Playlist = null;

	int _repeat = 1;
	float _durationOverride = -1f;
	string[] _testFilter;

	protected override void OnStart()
	{
		if ( Playlist is null || Playlist.Count < 1 )
		{
			Log.Error( "No benchmark playlist provided." );
			return;
		}

		var settings = Sandbox.LaunchArguments.GameSettings;
		if ( settings is not null )
		{
			if ( settings.TryGetValue( "benchmark.repeat", out var r ) && int.TryParse( r, out var ri ) )
				_repeat = Math.Max( 1, ri );

			if ( settings.TryGetValue( "benchmark.duration", out var d ) && float.TryParse( d, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var df ) )
				_durationOverride = df;

			if ( settings.TryGetValue( "benchmark.tests", out var tf ) && !string.IsNullOrEmpty( tf ) )
			{
				var arr = tf.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries );
				_testFilter = arr.Length > 0 ? arr : null;
			}
		}

		if ( _repeat > 1 ) Log.Info( $"Benchmark repeat: {_repeat}x" );
		if ( _durationOverride > 0 ) Log.Info( $"Benchmark duration override: {_durationOverride}s" );
		if ( _testFilter is not null ) Log.Info( $"Benchmark test filter: {string.Join( ", ", _testFilter )}" );

		GameObject.Flags |= GameObjectFlags.DontDestroyOnLoad;

		_ = RunTestsAsync( GameObject.EnabledToken );
	}

	Sandbox.Services.BenchmarkSystem benchmarkSystem;

	protected override void OnDestroy()
	{
		// The project can also run on editor builds that predate benchmark disposal.
		(benchmarkSystem as IDisposable)?.Dispose();
	}

	async Task RunTestsAsync( CancellationToken cancellationToken )
	{
		benchmarkSystem = new Sandbox.Services.BenchmarkSystem();

		IEnumerable<SceneFile> scenes = Playlist;

		// If a test filter was given, only LOAD the scenes it matches — no point streaming in 40 scenes
		// to benchmark one. Matches the scene's resource name (same string as the benchmark test name),
		// so +benchmark-tests particle,rendering.light lets you iterate fast on the noisy scenes.
		if ( _testFilter is { Length: > 0 } )
		{
			scenes = scenes.Where( s => _testFilter.Any( f => s.ResourceName.Contains( f, StringComparison.OrdinalIgnoreCase ) ) );
		}

		var sortedPlaylist = scenes.OrderBy( s => s.ResourceName ).ToArray();
		if ( sortedPlaylist.Length == 0 )
			Log.Warning( $"Benchmark test filter matched no scenes: {string.Join( ", ", _testFilter )}" );

		// The editor refreshes cloud references before Play. Standalone launches also
		// need the pinned resources before any scene is loaded or measured.
		if ( !Application.IsEditor )
		{
			var references = sortedPlaylist.SelectMany( s => s.GetReferencedPackages() ).Distinct( StringComparer.OrdinalIgnoreCase );
			foreach ( var reference in references )
			{
				await Cloud.Load( reference );
				cancellationToken.ThrowIfCancellationRequested();
				if ( Cloud.IsInstalled( reference ) ) continue;

				Log.Error( $"Could not load benchmark dependency '{reference}'." );
				Game.Close();
				return;
			}
		}

		_totalScenes = sortedPlaylist.Length;
		_currentSceneIndex = 0;

		foreach ( var scene in sortedPlaylist )
		{
			cancellationToken.ThrowIfCancellationRequested();
			_currentSceneIndex++;
			_currentSceneName = scene.ResourceName;
			_currentDuration = 0f;
			Log.Info( $"Loading Scene: {scene.ResourceName}" );

			var load = new SceneLoadOptions();
			load.SetScene( scene );
			load.ShowLoadingScreen = true;
			load.IsAdditive = false;

			Game.ActiveScene.Load( load );

			await WaitForSceneLoaded();

			cancellationToken.ThrowIfCancellationRequested();
			await RunSceneBenchmarks( cancellationToken );
		}

		cancellationToken.ThrowIfCancellationRequested();
		var guid = await benchmarkSystem.SendAsync( cancellationToken );
		cancellationToken.ThrowIfCancellationRequested();
		benchmarkSystem = default;

		Log.Info( $"Benchmark Submitted - got {guid} for session" );

		Game.Close();
	}

	async Task WaitForSceneLoaded()
	{
		var sw = Stopwatch.StartNew();
		while ( Game.ActiveScene is { IsLoading: true } )
		{
			if ( sw.Elapsed.TotalSeconds > 20 )
			{
				Log.Warning( "Scene load exceeded 20s; benchmarking anyway." );
				return;
			}

			await Task.Frame();
		}
	}

	async Task RunSceneBenchmarks( CancellationToken cancellationToken )
	{
		IEnumerable<IBenchmarkComponent> benchmarks = Scene.GetAllComponents<IBenchmarkComponent>();

		if ( _testFilter is not null )
			benchmarks = benchmarks.Where( m => _testFilter.Any( f =>
				m.Name.Contains( f, StringComparison.OrdinalIgnoreCase ) ) );

		var sceneBenchmarks = benchmarks.ToArray();
		Log.Info( $"Running {sceneBenchmarks.Length} Benchmarks." );

		foreach ( var mark in sceneBenchmarks )
		{
			for ( int rep = 1; rep <= _repeat; rep++ )
			{
				cancellationToken.ThrowIfCancellationRequested();
				_currentDuration = 0f;
				var runName = mark.Name;

				try
				{
					Game.SetRandomSeed( HashCode.Combine( Scene.Source?.ResourceName ?? "", mark.Name, rep ) );

					var sw = Stopwatch.StartNew();
					mark.Start();
					var startupTime = sw.Elapsed;

					// Wait until the benchmark reports it's ready (e.g. a map finished streaming in)
					// before we settle and start sampling, so load cost isn't counted as frame time.
					var readyTime = await WaitUntilReady( mark );

					await Task.Delay( 500 );
					cancellationToken.ThrowIfCancellationRequested();

					benchmarkSystem.Start( runName );
					benchmarkSystem.SetMetric( "StartDuration", startupTime.TotalSeconds );
					benchmarkSystem.SetMetric( "ReadyDuration", readyTime.TotalSeconds );

					_currentDuration = _durationOverride > 0 ? _durationOverride : mark.Duration;
					_currentElapsed = 0f;

					// Let time-based scenes anchor their motion to the window so it's identical every run.
					mark.OnBeginSample( _currentDuration );

					while ( mark.Frame() )
					{
						await Task.Frame();
						cancellationToken.ThrowIfCancellationRequested();
						_currentElapsed += Time.Delta;
						if ( _currentDuration > 0f && _currentElapsed >= _currentDuration )
							break;
					}

					sw = Stopwatch.StartNew();
					mark.End();
					benchmarkSystem.SetMetric( "EndDuration", sw.Elapsed.TotalSeconds );

					benchmarkSystem.Finish();
				}
				catch ( System.Exception e ) when ( e is not OperationCanceledException && !cancellationToken.IsCancellationRequested )
				{
					Log.Warning( e );
				}
			}
		}
	}

	/// <summary>
	/// Polls <see cref="IBenchmarkComponent.IsReady"/> each frame until it returns true, so a
	/// benchmark can defer measurement until its scene is fully prepared (e.g. a streamed map).
	/// Capped so a benchmark that never reports ready can't stall the whole run.
	/// </summary>
	async Task<TimeSpan> WaitUntilReady( IBenchmarkComponent mark )
	{
		const float timeout = 120f; // generous: a large map may need to download on first run

		var sw = Stopwatch.StartNew();
		float elapsed = 0f;

		while ( !mark.IsReady() )
		{
			if ( elapsed >= timeout )
			{
				Log.Warning( $"Benchmark '{mark.Name}' not ready after {timeout}s; measuring anyway." );
				break;
			}

			await Task.Frame();
			elapsed += Time.Delta;
		}

		return sw.Elapsed;
	}

	int _currentSceneIndex;
	int _totalScenes;
	string _currentSceneName;
	float _currentElapsed;
	float _currentDuration;

	protected override void OnUpdate()
	{
		base.OnUpdate();
		DrawBenchmarkOverlay();
		benchmarkSystem?.Sample();
	}

	void DrawBenchmarkOverlay()
	{
		var camera = Scene.Camera;
		if ( _currentSceneName is null || camera is null )
			return;

		using var painter = camera.BeginOverlay();
		var bounds = painter.Bounds;
		if ( bounds.Width <= 0 || bounds.Height <= 0 )
			return;

		const float height = 106;
		const float margin = 24;
		const float durationX = 150;

		var frameMs = PerformanceStats.LastSecond.FrameAvg;
		var gpuMs = PerformanceStats.GpuFrametime;
		var elapsed = MathF.Min( _currentElapsed, _currentDuration );
		var muted = new Color( 0.86f, 0.88f, 0.91f );
		var titleStyle = new TextStyle( "Poppins", 19 )
		{
			FontWeight = 500,
			Alignment = TextFlag.LeftTop | TextFlag.SingleLine
		}.WithShadow( Color.Black, 1f, 2f, 4f );
		painter.TextStyle = titleStyle;
		var counterX = painter.MeasureText( _currentSceneName ).x + 8;
		var labels = titleStyle with { FontSize = 16, Color = muted };
		var culture = CultureInfo.InvariantCulture;
		var counter = string.Create( culture, $"[{_currentSceneIndex:D2}/{_totalScenes:D2}]" );
		var counterStyle = labels with { FontName = "Roboto Mono" };
		painter.TextStyle = counterStyle;
		var counterWidth = MathF.Ceiling( painter.MeasureText( counter ).x ) + 4;
		var width = MathF.Max( 360, counterX + counterWidth );
		var scale = MathF.Min( 1, MathF.Min( bounds.Width / (width + margin * 2), bounds.Height / (height + margin * 2) ) );
		painter.Translate( margin * scale, margin * scale );
		painter.Scale( scale );

		painter.TextStyle = titleStyle;
		painter.Text( _currentSceneName, new Rect( 0, 0, width, 42 ) );
		painter.TextStyle = counterStyle;
		painter.Text( counter, new Rect( counterX, 2, counterWidth, 38 ) );

		painter.TextStyle = labels;
		painter.Text( "Frame time (ms)", new Rect( 0, 32, durationX, 36 ) );
		painter.Text( "Duration (s)", new Rect( durationX, 32, width - durationX, 36 ) );

		var values = labels with { FontSize = 26, FontWeight = 600, Color = Color.White };
		painter.TextStyle = values with { FontName = "Roboto Mono" };
		var frameLabel = frameMs > 0 ? frameMs.ToString( "F2", culture ) : "—";
		painter.Text( frameLabel, new Rect( 0, 52, durationX, 56 ) );
		var durationRect = new Rect( durationX, 52, width - durationX, 56 );
		if ( _currentDuration > 0 )
		{
			var totalLabel = _currentDuration.ToString( "00.0", culture );
			var elapsedLabel = elapsed.ToString( "F1", culture ).PadLeft( totalLabel.Length, '0' );
			painter.Text( $"{elapsedLabel} / {totalLabel}", durationRect );
		}
		else
		{
			painter.TextStyle = values;
			painter.Text( "Preparing", durationRect );
		}

		var gpuLabel = gpuMs > 0 ? gpuMs.ToString( "F2", culture ) : "—";
		var fpsLabel = frameMs > 0 ? (1000f / frameMs).ToString( "F0", culture ) : "—";
		painter.TextStyle = labels with { FontName = "Roboto Mono", FontSize = 14 };
		painter.Text( $"GPU (ms) {gpuLabel}", new Rect( 0, 85, durationX, 32 ) );
		painter.Text( $"FPS {fpsLabel}", new Rect( durationX, 85, width - durationX, 32 ) );
	}
}

public interface IBenchmarkComponent
{
	string Name { get; }

	/// <summary>
	/// How long to run this benchmark in seconds. Overridable via +benchmark-duration CLI flag.
	/// </summary>
	float Duration => 10f;

	void Start() { }
	void End() { }

	/// <summary>
	/// Called once, the moment the measured sampling window begins, with its length in seconds.
	/// Scenes with time-based motion (e.g. an orbiting camera) should reset their clock here and
	/// drive motion from sample-local time, so every run traces an identical path over the window
	/// rather than sampling a random slice of a global-time animation.
	/// </summary>
	void OnBeginSample( float duration ) { }

	/// <summary>
	/// Polled by the runner after Start() and before sampling begins. Return false while the
	/// benchmark is still preparing (e.g. a map streaming in) to defer measurement until ready.
	/// </summary>
	bool IsReady() => true;

	/// <summary>
	/// Called each frame. Return false to stop early for non-time reasons.
	/// Duration is handled by BenchmarkRunner, don't track time here.
	/// </summary>
	bool Frame() => true;
}
