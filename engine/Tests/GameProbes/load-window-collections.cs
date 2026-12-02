// A map's first seconds collect nothing old because of the renderer: no gen1 or gen2 collection that allocations set off
// (not one something asked for, as the loading screen's own background collection 2 s after it goes) in the LOAD_SECONDS
// (default 5) after a load's screen goes, unless the renderer allocated under a quarter of the bytes since the collection
// before it (Borealis.RendererAllocations.Total: what the renderer's frames, recording workers and culling jobs allocate).
// Every collection in the window is listed with its generation, reason and pause, and what was allocated in it by thread
// and type (the runtime's allocation ticks, one each ~100 KB), so a FAIL says where to look; a .nettrace of the run with
// allocation stacks says which code.
//
// A probe for the game's MCP C# runner (sbox -mcp, then `sbox-cli --call run_csharp '{"path":...}'`), run twice: once before
// the load, which arms it and returns, and again after, which waits (LOAD_WAIT seconds, default 60) for the first window
// after the arming to end and returns PASS or FAIL with the window's report. Any load that shows the loading screen for over a
// second counts: a game's start (`game <ident>`), a map change, Scene.Load. On matt-sbox:
// `STEPS="workshop-linux.cs load-window-collections.cs cmd:game+taxi.mow_the_lawn wait-game.cs wait:6 load-window-collections.cs" ~/matt/game.sh <tag>`
// with this file in ~/matt/probes.
var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
var domain = System.AppDomain.CurrentDomain;
const string Key = "load-window-collections";
if ( domain.GetData( Key ) is System.Collections.Generic.List<string> recorded )
{
	var wait = int.TryParse( Environment.GetEnvironmentVariable( "LOAD_WAIT" ), out var w ) ? w : 60;
	var clock = System.Diagnostics.Stopwatch.StartNew();
	while ( clock.Elapsed.TotalSeconds < wait )
	{
		lock ( recorded ) if ( recorded.Count > 0 ) break;
		await Task.Delay( 250 );
	}

	lock ( recorded )
	{
		if ( recorded.Count == 0 ) return $"FAIL: no load's screen went in the {wait} s waited";
		var report = string.Join( "\n", recorded );
		recorded.Clear();
		return report;
	}
}

var results = new System.Collections.Generic.List<string>();
domain.SetData( Key, results );
var seconds = double.TryParse( Environment.GetEnvironmentVariable( "LOAD_SECONDS" ), out var s ) ? s : 5;
var rendererTotal = domain.GetAssemblies().FirstOrDefault( a => a.GetName().Name == "Borealis" )?.GetType( "Borealis.RendererAllocations" )?.GetProperty( "Total", flags );
if ( rendererTotal is null ) return "FAIL: this build's Borealis.RendererAllocations has no Total";
long Renderer() => rendererTotal?.GetValue( null ) is long l ? l : 0;

var clock0 = System.Diagnostics.Stopwatch.StartNew();
double Now() => clock0.Elapsed.TotalSeconds;
var gate = new object();
var starts = new System.Collections.Generic.List<(double At, long Count, int Depth, int Reason, long Renderer, long Allocated)>();
var ticks = new System.Collections.Generic.List<(int Tid, string Type, long Bytes)>();
var inWindow = false;
string[] reasons = { "AllocSmall", "Induced", "LowMemory", "Empty", "AllocLarge", "OutOfSpaceSOH", "OutOfSpaceLOH", "InducedNotForced", "Internal", "InducedLowMemory", "InducedCompacting", "LowMemoryHost", "PMFullGC", "LowMemoryHostBlocking" };
string ThreadName( int tid )
{
	try { return System.IO.File.ReadAllText( $"/proc/self/task/{tid}/comm" ).Trim(); } catch { return $"thread {tid}"; }
}

var listener = new LoadWindowListener();
listener.OnEvent = e =>
{
	if ( e.EventId == 1 )
	{
		var p = e.Payload;
		// When it started (the event comes a little after, on the listener's thread)
		var at = Now() - Math.Max( 0, (DateTime.UtcNow - e.TimeStamp.ToUniversalTime()).TotalSeconds );
		lock ( gate ) starts.Add( (at, Convert.ToInt64( p[0] ), Convert.ToInt32( p[1] ), Convert.ToInt32( p[2] ), Renderer(), GC.GetTotalAllocatedBytes( false )) );
	}
	else if ( e.EventId == 10 && Volatile.Read( ref inWindow ) )
	{
		long bytes = 0; var type = "?";
		for ( int i = 0; i < e.PayloadNames.Count; i++ )
		{
			if ( e.PayloadNames[i] == "AllocationAmount64" ) bytes = Convert.ToInt64( e.Payload[i] );
			else if ( e.PayloadNames[i] == "TypeName" ) type = e.Payload[i] as string ?? "?";
		}
		lock ( gate ) ticks.Add( ((int)e.OSThreadId, type, bytes) );
	}
};
listener.Start();
domain.SetData( Key + ".listener", listener );

var watch = new System.Threading.Thread( () =>
{
	bool was = false; double shownAt = 0;
	while ( true )
	{
		var visible = LoadingScreen.IsVisible;
		if ( visible && !was ) shownAt = Now();
		was = visible;
		if ( visible || shownAt == 0 || Now() - shownAt < 1 ) { System.Threading.Thread.Sleep( 1 ); continue; }

		// The screen went: the window
		var t0 = Now();
		var unix0 = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
		var up = t0 - shownAt;
		shownAt = 0;
		var frame0 = Application.FrameCount;
		var allocated0 = GC.GetTotalAllocatedBytes( false );
		var renderer0 = Renderer();
		var pause0 = GC.GetTotalPauseDuration();
		var pauses = new System.Collections.Generic.Dictionary<long, double>();
		lock ( gate ) ticks.Clear();
		Volatile.Write( ref inWindow, true );
		var polled = -1;
		var back = false;
		while ( Now() - t0 < seconds && !(back = LoadingScreen.IsVisible) )
		{
			// GetGCMemoryInfo allocates: only after a collection
			var n = GC.CollectionCount( 0 );
			if ( n != polled )
			{
				polled = n;
				foreach ( var kind in new[] { GCKind.Ephemeral, GCKind.FullBlocking, GCKind.Background } )
				{
					var info = GC.GetGCMemoryInfo( kind );
					double pause = 0;
					foreach ( var d in info.PauseDurations ) pause += d.TotalMilliseconds;
					pauses[info.Index] = pause;
				}
			}
			System.Threading.Thread.Sleep( 1 );
		}
		Volatile.Write( ref inWindow, false );

		// The screen came back: the load wasn't over (a scene's load hides and shows it between its steps)
		if ( back )
		{
			shownAt = t0 - up;
			was = true;
			continue;
		}

		var allocated = GC.GetTotalAllocatedBytes( false ) - allocated0;
		var renderer = Renderer() - renderer0;
		var lines = new System.Collections.Generic.List<string>
		{
			$"screen up {up:F1} s, went at unix {unix0:F3} (for a trace); the {seconds} s after it went: {Application.FrameCount - frame0} frames, {allocated >> 10} KiB allocated, the renderer's {renderer >> 10} KiB; {(GC.GetTotalPauseDuration() - pause0).TotalMilliseconds:F0} ms paused"
		};
		System.Collections.Generic.List<(double At, long Count, int Depth, int Reason, long Renderer, long Allocated)> all;
		System.Collections.Generic.List<(int Tid, string Type, long Bytes)> window;
		lock ( gate ) { all = starts.ToList(); window = ticks.ToList(); }
		var failed = 0;
		for ( int i = 0; i < all.Count; i++ )
		{
			var g = all[i];
			if ( g.At < t0 || g.At >= t0 + seconds ) continue;
			var reason = g.Reason >= 0 && g.Reason < reasons.Length ? reasons[g.Reason] : g.Reason.ToString();
			var line = $"  gc #{g.Count} gen{g.Depth} {reason} at +{g.At - t0:F2} s, {(pauses.TryGetValue( g.Count, out var p ) ? $"{p:F1} ms" : "pause not seen")}";
			if ( g.Depth >= 1 && g.Reason is 0 or 4 or 5 or 6 && i > 0 )
			{
				var before = all[i - 1];
				var bytes = Math.Max( 1, g.Allocated - before.Allocated );
				var share = (double)(g.Renderer - before.Renderer) / bytes;
				var ours = share >= 0.25;
				if ( ours ) failed++;
				line += $": set off by allocations, {bytes >> 10} KiB since gc #{before.Count}, the renderer's {share:P0}{( ours ? "  <- the renderer's" : "" )}";
			}
			lines.Add( line );
		}
		var names = window.Select( x => x.Tid ).Distinct().ToDictionary( x => x, ThreadName );
		string Top( System.Func<(int Tid, string Type, long Bytes), string> key, int n ) => string.Join( ", ", window.GroupBy( key ).Select( x => (x.Key, B: x.Sum( y => y.Bytes )) ).OrderByDescending( x => x.B ).Take( n ).Select( x => $"{x.Key} {x.B >> 10} KiB" ) );
		lines.Add( $"  allocated by thread: {Top( x => names[x.Tid], 10 )}" );
		lines.Add( $"  by thread and type: {Top( x => $"[{names[x.Tid]}] {x.Type}", 12 )}" );
		lines.Insert( 0, failed == 0 ? "PASS" : $"FAIL: {failed} gen1/gen2 collections set off by the renderer's allocations in the {seconds} s after the load" );
		lock ( results ) results.Add( string.Join( "\n", lines ) );
	}
} ) { IsBackground = true, Name = "load window collections" };
watch.Start();
return $"armed: the {seconds} s after the next load's screen goes; run this again after the load";
}
}

// The runner wraps this file in a method: the braces above close it and its class, and the runner's own end Tail and this class
class LoadWindowListener : System.Diagnostics.Tracing.EventListener
{
	public System.Action<System.Diagnostics.Tracing.EventWrittenEventArgs> OnEvent;
	System.Diagnostics.Tracing.EventSource runtime;
	bool started;

	protected override void OnEventSourceCreated( System.Diagnostics.Tracing.EventSource source )
	{
		if ( source.Name == "Microsoft-Windows-DotNETRuntime" ) runtime = source;
	}

	/// <summary>The runtime's GC events (keyword 1), verbose for its allocation ticks.</summary>
	public void Start()
	{
		started = true;
		if ( runtime is not null ) EnableEvents( runtime, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1 );
	}

	protected override void OnEventWritten( System.Diagnostics.Tracing.EventWrittenEventArgs e )
	{
		if ( started ) OnEvent?.Invoke( e );
	}

	static object Tail()
	{
