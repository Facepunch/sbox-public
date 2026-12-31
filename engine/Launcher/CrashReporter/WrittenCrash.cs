using Sandbox.Crash;
using System.Text;

namespace CrashReporter;

/// <summary>
/// What the engine wrote to the game folder about a crash before reporting it: its own minidump, and the crashed thread's C#
/// stack beside it, which can't be read from a minidump of the engine's runtime.
/// </summary>
sealed record WrittenCrash( string DumpPath, MinidumpException Exception, List<CrashFrame> ManagedStack )
{
	static readonly TimeSpan MaxAge = TimeSpan.FromMinutes( 2 );

	string StackPath => StackPathOf( DumpPath );
	static string StackPathOf( string dumpPath ) => $"{dumpPath}.stack";

	/// <summary>The one that's of the same crash as the report. Null if there isn't one.</summary>
	public static WrittenCrash? Find( string gameFolder, MinidumpException? reported )
	{
		if ( reported is null ) return null;

		foreach ( var file in Recent( gameFolder ) )
		{
			try
			{
				using var stream = file.OpenRead();
				if ( MinidumpException.Read( stream ) is { } exception && exception.IsSameAs( reported ) )
					return new WrittenCrash( file.FullName, exception, ReadManagedStack( StackPathOf( file.FullName ) ) );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				// Another crash's, still being written
				Console.WriteLine( $"Couldn't read {file.Name}: {e.Message}" );
			}
		}

		return null;
	}

	static FileInfo[] Recent( string gameFolder )
	{
		try
		{
			return [.. new DirectoryInfo( gameFolder ).GetFiles( "*.mdmp" ).Where( x => DateTime.UtcNow - x.LastWriteTimeUtc < MaxAge ).OrderByDescending( x => x.LastWriteTimeUtc )];
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Console.WriteLine( $"Couldn't look for the engine's minidump: {e.Message}" );
			return [];
		}
	}

	static List<CrashFrame> ReadManagedStack( string path )
	{
		try
		{
			return File.Exists( path ) ? CrashDetails.FromLine( File.ReadAllText( path ) )?.Frames ?? [] : [];
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException )
		{
			Console.WriteLine( $"Couldn't read the managed stack: {e.Message}" );
			return [];
		}
	}

	/// <summary>Attach the C# stack to the report, where the native one only has addresses for it.</summary>
	public void AttachManagedStack( Envelope envelope )
	{
		if ( ManagedStack.Count == 0 ) return;

		var text = new StringBuilder();
		text.AppendLine( "=== Managed Stack Traces ===" );
		text.AppendLine();
		text.AppendLine( $"--- Thread {Exception.ThreadId} ---" );
		text.AppendLine();
		for ( var i = 0; i < ManagedStack.Count; i++ ) text.AppendLine( $"  [{i,2}] {ManagedStack[i]}" );

		envelope.AddAttachment( "managed_stacks.txt", Encoding.UTF8.GetBytes( text.ToString() ), "text/plain" );
	}

	/// <summary>Players have no use for the files once they're in the report.</summary>
	public void Delete()
	{
		foreach ( var path in new[] { DumpPath, StackPath } )
		{
			try { File.Delete( path ); }
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException ) { Console.WriteLine( $"Failed to delete {path}: {e.Message}" ); }
		}
	}
}
