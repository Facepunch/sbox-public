using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using static Facepunch.Constants;

namespace Facepunch.Steps;

/// <summary>
/// Counts the tracked files carrying a Valve copyright header, and their lines, and compares them with the checked-in
/// baseline (<see cref="BaselinePath"/>). The number of files can only go down: a new Valve file fails. Lines are reported
/// and noted when they change, but don't fail: porting work edits Valve files on its way to removing them, and that can add
/// lines to a file that later goes whole.
/// The Steamworks SDK (<c>src/public/steam</c>) and <c>src/thirdparty</c> aren't Source 2 and aren't counted.
/// </summary>
internal static partial class ValveLines
{
	/// <summary>Repo-relative path of the baseline: the total lines, then the number of files, one a line.</summary>
	internal const string BaselinePath = "engine/Tools/SboxBuild/valve-lines.txt";

	static readonly string[] Excluded = ["src/thirdparty/", "src/public/steam/"];

	internal static ExitCode Run( bool update ) => BuildDisplay.Run( "Valve lines", () => Check( Directory.GetCurrentDirectory(), update ) );

	static ExitCode Check( string repoRoot, bool update )
	{
		var files = TrackedFiles( repoRoot );
		if ( files is null )
		{
			Log.Error( "git ls-files failed" );
			return ExitCode.Failure;
		}

		var count = Count( repoRoot, files, out var byFolder, out var fileCount );
		foreach ( var (folder, lines) in byFolder.OrderByDescending( p => p.Value ).Take( 15 ) )
			Log.Info( $"  {lines,9:N0}  {folder}" );
		Log.Info( $"Valve lines: {count:N0} in {fileCount:N0} files" );

		var baselineFile = Path.Combine( repoRoot, BaselinePath );
		if ( update )
		{
			File.WriteAllText( baselineFile, $"{count}\n{fileCount}\n" );
			Log.Info( $"Wrote {BaselinePath}" );
			return ExitCode.Success;
		}

		var baselineParts = File.Exists( baselineFile ) ? File.ReadAllText( baselineFile ).Split( '\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) : [];
		if ( baselineParts.Length < 2 || !long.TryParse( baselineParts[0], out var baseline ) || !int.TryParse( baselineParts[1], out var baselineFiles ) )
		{
			Log.Error( $"{BaselinePath} is missing or isn't a number. Run `SboxBuild valve-lines --update` and commit it." );
			return ExitCode.Failure;
		}

		if ( fileCount > baselineFiles )
		{
			Log.Error( $"This adds {fileCount - baselineFiles:N0} files of Valve code ({fileCount:N0}, baseline {baselineFiles:N0}). Valve files can only go down." );
			GitHubActions.Note( $"Adds {fileCount - baselineFiles:N0} Valve files" );
			return ExitCode.Failure;
		}

		if ( count > baseline )
		{
			Log.Warning( $"Valve lines went up by {count - baseline:N0} ({count:N0}, baseline {baseline:N0}) in files that were already Valve's." );
			GitHubActions.Note( $"Adds {count - baseline:N0} lines to Valve files" );
			return ExitCode.Success;
		}

		if ( count < baseline )
		{
			// Removing Valve code is the point: it passes, and the note asks for the baseline to come down with it
			Log.Warning( $"Valve lines went down by {baseline - count:N0} ({count:N0}, baseline {baseline:N0}). Lower the baseline: run `SboxBuild valve-lines --update` and commit {BaselinePath}." );
			GitHubActions.Note( $"Removes {baseline - count:N0} Valve lines: update {BaselinePath}" );
			return ExitCode.Success;
		}

		Log.Info( $"Valve lines match the baseline ({baseline:N0})" );
		return ExitCode.Success;
	}

	/// <summary>Every tracked path (repo-relative, forward slashes), or null when git fails.</summary>
	static List<string> TrackedFiles( string repoRoot )
	{
		var info = new ProcessStartInfo( "git", "ls-files -z" )
		{
			WorkingDirectory = repoRoot,
			RedirectStandardOutput = true,
			UseShellExecute = false,
			StandardOutputEncoding = Encoding.UTF8,
		};
		using var process = Process.Start( info );
		var output = process.StandardOutput.ReadToEnd();
		process.WaitForExit();
		return process.ExitCode == 0 ? [.. output.Split( '\0', StringSplitOptions.RemoveEmptyEntries )] : null;
	}

	/// <summary>Total lines in the Valve files among <paramref name="files"/>, with the lines per top two folder levels.</summary>
	internal static long Count( string repoRoot, IEnumerable<string> files, out Dictionary<string, long> byFolder, out int fileCount )
	{
		byFolder = new Dictionary<string, long>( StringComparer.Ordinal );
		fileCount = 0;
		long total = 0;
		var buffer = new byte[64 * 1024];

		foreach ( var file in files )
		{
			if ( Excluded.Any( e => file.StartsWith( e, StringComparison.Ordinal ) ) ) continue;

			var path = Path.Combine( repoRoot, file );
			if ( !File.Exists( path ) ) continue;

			var lines = ValveFileLines( path, buffer );
			if ( lines == 0 ) continue;

			fileCount++;
			total += lines;
			var parts = file.Split( '/' );
			var folder = parts.Length > 2 ? $"{parts[0]}/{parts[1]}" : parts[0];
			byFolder[folder] = byFolder.GetValueOrDefault( folder ) + lines;
		}

		return total;
	}

	/// <summary>The file's line count when its header is Valve's copyright, otherwise 0. Binary files are never Valve's here.</summary>
	static long ValveFileLines( string path, byte[] buffer )
	{
		using var stream = new FileStream( path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan );
		var read = stream.Read( buffer, 0, buffer.Length );
		if ( read == 0 ) return 0;

		var head = buffer.AsSpan( 0, read );
		if ( head.Contains( (byte)0 ) ) return 0;
		if ( !IsValveHeader( Encoding.Latin1.GetString( head[..Math.Min( read, HeaderBytes )] ) ) ) return 0;

		long lines = 0;
		var last = (byte)0;
		while ( read > 0 )
		{
			var span = buffer.AsSpan( 0, read );
			lines += span.Count( (byte)'\n' );
			last = span[^1];
			read = stream.Read( buffer, 0, buffer.Length );
		}

		return last == '\n' ? lines : lines + 1;
	}

	/// <summary>How far into a file its copyright header may be.</summary>
	const int HeaderBytes = 600;

	/// <summary>
	/// Valve's copyright headers vary (Corporation, LLC, L.L.C., Software), but one line of each names the company beside a
	/// copyright or rights notice. Requiring both on one line keeps files that only mention Valve, like this one, out.
	/// </summary>
	internal static bool IsValveHeader( string head ) => head.Split( '\n' ).Any( line => Company().IsMatch( line ) && Notice().IsMatch( line ) );

	[GeneratedRegex( @"\bValve,? (Corporation|Software|LLC|L\.L\.C)" )]
	private static partial Regex Company();

	[GeneratedRegex( @"copyright|all rights reserved", RegexOptions.IgnoreCase )]
	private static partial Regex Notice();
}
