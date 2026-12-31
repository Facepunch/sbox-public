using Sandbox.Crash;
using System.Text;
using System.Text.Json.Nodes;

namespace CrashReporter;

/// <summary>Turns a crash report into what the crash window shows.</summary>
static class CrashSummary
{
	/// <summary>Programs the user starts, so can start again. Workers are started by something that handles them dying.</summary>
	static readonly string[] Restartable = ["sbox", "sbox-dev"];

	/// <summary>What the report says without opening its minidump.</summary>
	public static CrashDetails Describe( JsonObject? report, string? gameRoot )
	{
		var tags = report?["tags"] as JsonObject;
		var process = report?["contexts"]?["process"] as JsonObject;
		var name = Text( process, "name" );
		name = string.IsNullOrEmpty( name ) ? "s&box" : name.Split( '.' )[0];

		var details = new CrashDetails { Process = name, Reason = "The program stopped unexpectedly" };

		AddFact( details, "Version", Text( report, "release" ) is { } release and not "no-version" ? release : "Local build" );
		AddFact( details, "Game", Text( tags, "game" ) );
		AddFact( details, "Map", Text( tags, "map" ) );
		AddFact( details, "Thread", Text( tags, "crash_thread" ) is { } thread and not "unnamed" ? thread : null );

		// What the thread had asked of the graphics driver, when it crashed inside it
		AddFact( details, "Vulkan call", Text( tags, "vk_call" ) );
		AddFact( details, "Shader", Text( tags, "vk_shader" ) );

		AddFact( details, "GPU", Text( tags, "gpu" ) );
		AddFact( details, "Driver", Text( tags, "gpudriver" ) );
		AddFact( details, "CPU", Text( tags, "cpu" ) );
		AddFact( details, "Memory", Text( tags, "mem" ) );

		if ( gameRoot is not null && Restartable.Contains( name, StringComparer.OrdinalIgnoreCase ) )
		{
			var path = Path.Combine( gameRoot, OperatingSystem.IsWindows() ? $"{name}.exe" : name );
			if ( File.Exists( path ) )
			{
				details.RestartPath = path;
				details.RestartArguments = CrashDetails.Arguments( Text( process, "cmdline" ) ?? "" );
			}
		}

		return details;
	}

	/// <summary>The native half of the crashed thread's stack, then <paramref name="managed"/>, the half the engine wrote.</summary>
	public static List<CrashFrame> Stack( List<CrashFrame> native, IReadOnlyList<CrashFrame> managed, MinidumpException? exception )
	{
		// Where it crashed is known without having read any of the stack
		if ( native.Count == 0 && exception is not null ) native.Add( new CrashFrame { Module = "unknown", Method = $"0x{exception.InstructionPointer:x16}" } );
		return [.. native, .. managed.Take( CrashDump.MaxFrames - native.Count )];
	}

	/// <summary>The end of the log that was attached to the report.</summary>
	public static void AddLog( CrashDetails details, Envelope envelope )
	{
		var log = envelope.Items.LastOrDefault( x => x.TryGetHeader( "filename" )?.EndsWith( ".log", StringComparison.OrdinalIgnoreCase ) == true );
		if ( log is not null ) details.Log = CrashDetails.Tail( Encoding.UTF8.GetString( log.Payload ) );
	}

	static void AddFact( CrashDetails details, string name, string? value )
	{
		if ( !string.IsNullOrWhiteSpace( value ) ) details.Facts.Add( new CrashFact { Name = name, Value = value.Trim() } );
	}

	static string? Text( JsonObject? json, string name ) => json?[name] is JsonValue value && value.TryGetValue( out string? text ) ? text : null;
}
