// Steady frames allocate nothing, in the game's own window: the frame loop hands each frame to the frame thread, the
// recording workers record it and the swap chain presents it, with no flush between frames. Every thread counts
// (frame_allocations' every-thread column), not just the main and render threads. The scene's camera draws a nested
// camera's view through a command list (DrawView into a target with depth, as a security camera's screen is drawn) and
// runs a command list callback (AddAction) every frame.
//
// A probe for the game's MCP C# runner (sbox -mcp, then `sbox-cli --call run_csharp '{"path":...}'`), run
// once a map is loaded with a scene camera: on matt-sbox, `STEPS="workshop-linux.cs probe-construct.cs
// steady-frame-allocations.cs" ~/matt/game.sh <tag>` with this file in ~/matt/probes. Env STEADY_SETTLE (seconds to let the
// views warm up first, default 20), STEADY_FRAMES (frames measured, default 1000) and STEADY_PLAIN=1 (the scene's camera
// alone, no nested view or callback, to tell their bytes from the rest). Returns PASS when every frame of the
// window allocated nothing on every thread, else FAIL with frame_allocations' report.
var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Instance;
var scene = typeof( Application ).GetMethod( "GetActiveScene", flags ).Invoke( null, null ) as Scene;
if ( scene is null ) return "FAIL: no scene (load a map first)";
var camera = scene.Camera;
if ( camera is null ) return "FAIL: the scene has no camera";

var settle = int.Parse( Environment.GetEnvironmentVariable( "STEADY_SETTLE" ) is { Length: > 0 } s ? s : "20" );
var frames = int.Parse( Environment.GetEnvironmentVariable( "STEADY_FRAMES" ) is { Length: > 0 } f ? f : "1000" );

// The nested camera, off on its own (it draws only through the command list), looking back at the main camera's view
long callbacks = 0;
var plain = Environment.GetEnvironmentVariable( "STEADY_PLAIN" ) == "1";
Sandbox.Rendering.CommandList commands = null;
if ( !plain ) using ( scene.Push() )
{
	var nested = new GameObject( true, "steady allocations nested camera" ).Components.Create<CameraComponent>();
	nested.IsMainCamera = false;
	nested.WorldPosition = camera.WorldPosition + camera.WorldRotation.Right * 400;
	nested.WorldRotation = camera.WorldRotation;
	nested.FieldOfView = 70;
	nested.Enabled = false;

	commands = new Sandbox.Rendering.CommandList( "steady allocations" );
	var target = commands.GetRenderTarget( "steady allocations nested view", 4, ImageFormat.RGBA16161616F, ImageFormat.D24S8 );
	commands.DrawView( nested, target, new Sandbox.Rendering.ViewSetup { ViewHash = 0x5ead1 } );
	// The callback a command list runs as it plays (internal: what the engine's own command lists hand game code through)
	typeof( Sandbox.Rendering.CommandList ).GetMethod( "AddAction", flags ).Invoke( commands, new object[] { (Action)(() => callbacks++) } );
	camera.AddCommandList( commands, Sandbox.Rendering.Stage.AfterOpaque );
}

var engine = typeof( Scene ).Assembly;
var counters = engine.GetType( "Sandbox.Diagnostics.FrameAllocations" );
var main = counters.GetMethod( "Main", flags );
var render = counters.GetMethod( "Render", flags );
var all = counters.GetMethod( "All", flags );
var report = counters.GetMethod( "Report", flags );
var reportAt = counters.GetField( "reportAt", flags );
if ( all is null ) return "FAIL: this build's frame_allocations doesn't count every thread";

// Let the views and their pipelines, targets and caches settle, then time a few frames to know how long the window takes
await Task.Delay( settle * 1000 );
var before = Application.FrameCount;
var clock = System.Diagnostics.Stopwatch.StartNew();
await Task.Delay( 2000 );
var fps = (Application.FrameCount - before) / clock.Elapsed.TotalSeconds;
var callbacksBefore = callbacks;

// frame_allocations' window starts two frames after this one: nothing of this probe runs in it but the one wait
var windowStart = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
counters.GetMethod( "Measure", flags ).Invoke( null, new object[] { frames } );
var from = (ulong)counters.GetField( "reportFrom", flags ).GetValue( null );
var to = (ulong)reportAt.GetValue( null );
await Task.Delay( (int)((frames + 8) / Math.Max( fps, 1 ) * 1000 * 1.25) + 500 );
while ( (ulong)reportAt.GetValue( null ) != 0 ) await Task.Delay( 500 );
var windowEnd = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
var ran = callbacks - callbacksBefore;

long mainBytes = 0, renderBytes = 0, allBytes = 0;
int counted = 0;
for ( var frame = from; frame <= to; frame++ )
{
	var a = (long)all.Invoke( null, new object[] { frame } );
	if ( a < 0 ) continue;
	counted++;
	allBytes += a;
	mainBytes += Math.Max( (long)main.Invoke( null, new object[] { frame } ), 0 );
	renderBytes += Math.Max( (long)render.Invoke( null, new object[] { frame } ), 0 );
}

if ( commands is not null ) camera.RemoveCommandList( commands );
var text = (string)report.Invoke( null, new object[] { from, to } );
var verdict = counted >= frames * 9 / 10 && (ran > 0 || plain) && allBytes == 0 && mainBytes == 0 && renderBytes == 0 ? "PASS" : "FAIL";
return $"{verdict}{(plain ? " (plain)" : "")}: {counted} of {frames} frames counted at {fps:F0} fps, the callback ran {ran} times; main {mainBytes} B, render {renderBytes} B, every thread {allBytes} B; window {windowStart:F1} to {windowEnd:F1} (unix s)\n{text}";
