#nullable enable

using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sandbox.Crash;

/// <summary>
/// What the crash window shows. Whatever opens the window writes one of these as a line of JSON to its standard
/// input, and another whenever something in it changes. CrashReporter compiles this file itself, to not need our assemblies.
/// </summary>
internal sealed class CrashDetails
{
	/// <summary>The program that crashed, "sbox-dev".</summary>
	public string Process { get; set; } = "";

	/// <summary>What happened, "Access violation reading 0x0000000000000000".</summary>
	public string Reason { get; set; } = "";

	/// <summary>The crashed thread's stack, innermost frame first. Null while it's still being read.</summary>
	public List<CrashFrame>? Frames { get; set; }

	/// <summary>Text to show in place of a stack, for a crash that isn't in anyone's code.</summary>
	public string? Report { get; set; }

	/// <summary>Name and value pairs, in the order they're shown.</summary>
	public List<CrashFact> Facts { get; set; } = [];

	/// <summary>The end of the crashed program's log.</summary>
	public string? Log { get; set; }

	public CrashUpload Upload { get; set; }

	/// <summary>Where the report can be read once it's sent.</summary>
	public string? ReportUrl { get; set; }

	/// <summary>The sent report, for attaching what the user writes to it. Null when it can't take a comment.</summary>
	public string? EventId { get; set; }

	/// <summary>Where <see cref="EventId"/> was sent.</summary>
	public string? Dsn { get; set; }

	/// <summary>The executable to start again. Null when it isn't something the user starts.</summary>
	public string? RestartPath { get; set; }

	/// <summary>The command line it was started with, without the executable.</summary>
	public string? RestartArguments { get; set; }

	/// <summary>The minidump of a crash that wasn't sent, so is only on this computer.</summary>
	public string? DumpPath { get; set; }

	/// <summary>The last lines of a log, as many as are worth showing.</summary>
	public static string Tail( string text, int lines = 400 )
	{
		var at = text.TrimEnd().Length;
		text = text[..at];
		while ( lines-- > 0 && at > 0 ) at = text.LastIndexOf( '\n', at - 1 );
		return at > 0 ? text[(at + 1)..] : text;
	}

	/// <summary>A command line without the executable it starts with.</summary>
	public static string Arguments( string commandLine )
	{
		commandLine = commandLine.TrimStart();
		var end = commandLine.StartsWith( '"' ) ? commandLine.IndexOf( '"', 1 ) + 1 : commandLine.IndexOf( ' ' );
		return end > 0 ? commandLine[end..].Trim() : "";
	}

	/// <summary>One line, however long the text in it is.</summary>
	public string ToLine() => JsonSerializer.Serialize( this, CrashJsonContext.Default.CrashDetails );

	public static CrashDetails? FromLine( string line ) => JsonSerializer.Deserialize( line, CrashJsonContext.Default.CrashDetails );
}

internal enum CrashUpload
{
	/// <summary>Nothing is sent.</summary>
	None,

	/// <summary>Handed to error reporting, which doesn't say what became of it.</summary>
	Reported,
	Sending,
	Sent,
	Failed
}

internal sealed class CrashFact
{
	public string Name { get; set; } = "";
	public string Value { get; set; } = "";
}

internal sealed class CrashFrame
{
	/// <summary>The file the code is in, "engine2.dll".</summary>
	public string Module { get; set; } = "";

	/// <summary>The function, or an offset into <see cref="Module"/> without symbols for it.</summary>
	public string Method { get; set; } = "";

	/// <summary>The source file and line, when the symbols have them.</summary>
	public string? Source { get; set; }

	public bool IsManaged { get; set; }

	/// <summary>Whether <see cref="Method"/> is a name rather than an offset.</summary>
	public bool HasSymbol { get; set; }

	public override string ToString() => Source is null ? $"{Module}!{Method}" : $"{Module}!{Method} ({Source})";
}

[JsonSourceGenerationOptions( DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull )]
[JsonSerializable( typeof( CrashDetails ) )]
internal sealed partial class CrashJsonContext : JsonSerializerContext;
