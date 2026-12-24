using Sandbox.Crash;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Sandbox.Engine;

/// <summary>
/// Opens the crash window for an end this process saw coming: an exception nothing handled, a lost graphics device.
/// A native crash is CrashReporter's, which opens the same window.
/// </summary>
[SkipHotload]
internal static partial class CrashDialog
{
	/// <summary>For a launcher to say so before <see cref="Application"/> knows what it is.</summary>
	internal static bool LaunchedUnattended { get; set; }

	/// <summary>Whether there's nobody to show a crash to.</summary>
	internal static bool IsUnattended => LaunchedUnattended || Application.IsHeadless || Application.IsDedicatedServer || Application.IsBenchmark
		|| Application.IsUnitTest || !string.IsNullOrEmpty( Environment.GetEnvironmentVariable( "CI" ) );

	/// <summary>Show an exception that's ending the process. False if the window didn't come up.</summary>
	public static bool Show( Exception exception, SentReport sent )
	{
		if ( exception is TargetInvocationException { InnerException: { } inner } ) exception = inner;
		return Open( new CrashDetails { Reason = $"{exception.GetType().Name}: {exception.Message}", Frames = Frames( exception ), Upload = Reported( ErrorReporter.IsUsingSentry ) }, sent );
	}

	/// <summary>Show a failure that has a report rather than a stack. False if the window didn't come up.</summary>
	public static bool ShowReport( string reason, string report, SentReport sent ) =>
		Open( new CrashDetails { Reason = reason, Report = report, Upload = Reported( sent is not null ) }, sent );

	static CrashUpload Reported( bool reported ) => reported ? CrashUpload.Reported : CrashUpload.None;

	static bool Open( CrashDetails details, SentReport sent )
	{
		try
		{
			if ( IsUnattended || Application.IsStandalone || Environment.ProcessPath is not { } path ) return false;

			details.Process = Path.GetFileNameWithoutExtension( path );
			details.RestartPath = path;
			details.RestartArguments = CrashDetails.Arguments( Environment.CommandLine );
			details.EventId = sent?.EventId;
			details.Dsn = sent?.Dsn;

			// A build without a version is all zeros
			Fact( "Version", Application.Version?.Trim( '0', '.' ) is { Length: > 0 } ? Application.Version : "Local build" );
			Fact( "Game", Application.GameIdent );
			Fact( "GPU", SystemInfo.Gpu );
			Fact( "Driver", SystemInfo.GpuVersion );
			Fact( "CPU", SystemInfo.ProcessorName );

			details.Log = Log( details.Process );

			using var window = CrashWindowProcess.Open( Environment.CurrentDirectory, details );
			if ( window is null ) return false;
			if ( window.WaitUntilShown() ) return true;

			window.Kill();
			return false;
		}
		catch ( Exception )
		{
			// The process is already ending over something else
			return false;
		}

		void Fact( string name, string value )
		{
			// SystemInfo has "unset" until it's been filled in
			if ( !string.IsNullOrWhiteSpace( value ) && value != "unset" ) details.Facts.Add( new CrashFact { Name = name, Value = value } );
		}
	}

	static string Log( string process )
	{
		try
		{
			// We're still writing it
			using var stream = new FileStream( Path.Combine( Environment.CurrentDirectory, "logs", $"{process}.log" ), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete );
			stream.Position = Math.Max( 0, stream.Length - 256 * 1024 );
			using var reader = new StreamReader( stream );
			return CrashDetails.Tail( reader.ReadToEnd() );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			return null;
		}
	}

	/// <summary>Where it was thrown first, then where each exception that wrapped it was.</summary>
	internal static List<CrashFrame> Frames( Exception exception )
	{
		var frames = exception.InnerException is { } inner ? Frames( inner ) : [];
		frames.AddRange( Frames( new StackTrace( exception, true ) ) );
		return frames;
	}

	internal static List<CrashFrame> Frames( StackTrace stack )
	{
		var frames = new List<CrashFrame>();
		foreach ( var frame in stack.GetFrames() )
		{
			if ( frame.GetMethod() is not { } method ) continue;
			var file = frame.GetFileName();
			frames.Add( new CrashFrame
			{
				Module = method.Module.Name is { Length: > 0 } module && module[0] != '<' ? module : method.Module.Assembly.GetName().Name,
				Method = $"{Name( method )}({string.Join( ", ", method.GetParameters().Select( x => x.ParameterType.Name ) )})",
				Source = file is null ? null : $"{Path.GetFileName( file )}:{frame.GetFileLineNumber()}",
				IsManaged = true,
				HasSymbol = true
			} );

			// Only native code can call one of these, and what it was isn't in a managed stack
			if ( method.IsDefined( typeof( System.Runtime.InteropServices.UnmanagedCallersOnlyAttribute ) ) )
				frames.Add( new CrashFrame { Module = "native", Method = "..." } );
		}
		return frames;
	}

	/// <summary>An async method or iterator runs as Type+&lt;Method&gt;d__1.MoveNext, which is only the method to whoever wrote it.</summary>
	static string Name( MethodBase method )
	{
		var type = method.DeclaringType;
		if ( type is null ) return method.Name;
		if ( method.Name == "MoveNext" && type.DeclaringType is { } outer && type.Name.StartsWith( '<' ) && type.Name.IndexOf( '>' ) is > 1 and var end )
			return $"{outer.FullName}.{type.Name[1..end]}";
		return $"{FileLocal().Replace( type.FullName ?? type.Name, "" )}.{method.Name}";
	}

	/// <summary>What the compiler puts before the name of a file-local type.</summary>
	[GeneratedRegex( "<[^>]*>F[0-9A-F]{64}__" )]
	private static partial Regex FileLocal();
}
