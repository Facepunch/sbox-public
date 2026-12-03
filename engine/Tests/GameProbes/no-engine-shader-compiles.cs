// No engine shader compiles at run time: every one the game draws with comes from the offline SPIR-V build-shaders makes
// (name.shader_c beside each Slang .shader, the converted core surfaces' in the core shaders, the GPU-driven variants). A
// package's or game code's shaders may still compile (their embedded source, a missing GPU-driven variant); an engine
// shader's compile means build-shaders missed it, or its compile isn't read as current (identity, cache key, variant).
//
// A probe for the game's MCP C# runner (sbox -mcp, then `sbox-cli --call run_csharp '{"path":...}'`), run after the maps
// the session plays, from an empty shader cache (game/.source2/borealis{passes,surfaces,embedded,gpudriven,shaderupgrade}
// cleared). On matt-sbox: `STEPS="workshop-linux.cs cmd:game+/work/game/addons/sandbox/sandbox.sbproj+facepunch.construct
// <wait for the map> no-engine-shader-compiles.cs" ~/matt/game.sh <tag>` with this file in ~/matt/probes (a `cmd:` step's
// `+` read as spaces). Returns PASS with the run-time compile summary, else FAIL with each engine shader's compile (what,
// combo values, why, its source).
var flags = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
var compiles = AppDomain.CurrentDomain.GetAssemblies().Select( a => a.GetType( "Borealis.Backend.RuntimeShaderCompiles" ) ).FirstOrDefault( t => t is not null );
if ( compiles is null ) return "FAIL: no Borealis.Backend.RuntimeShaderCompiles (run with -borealisvulkan)";
var summary = (string)compiles.GetMethod( "Summary", flags ).Invoke( null, null );
var engine = ((System.Collections.IEnumerable)compiles.GetProperty( "Engine", flags ).GetValue( null )).Cast<object>().ToList();
if ( engine.Count == 0 ) return $"PASS: {summary}";
return $"FAIL: {engine.Count} engine shader compiles at run time. {summary}\n" + string.Join( "\n", engine.Select( c =>
{
	var t = c.GetType();
	return $"  {t.GetProperty( "What" ).GetValue( c )} ({t.GetProperty( "Cause" ).GetValue( c )}) {t.GetProperty( "Path" ).GetValue( c )}";
} ) );
