using System.Text.Json;

namespace Facepunch.Steps;

internal partial class Test
{
	/// <summary>Where Linux test hosts that crash write .NET's crash reports (<c>&lt;project&gt;.&lt;pid&gt;.crashreport.json</c>).</summary>
	private static string CrashFolder( string engineDir ) => Path.Combine( engineDir, "TestResults", "sboxbuild", "crashes" );

	/// <summary>
	/// .NET's crash report (<c>DOTNET_EnableCrashReportOnly</c>), read back for the log: the crashed thread's frames, innermost
	/// first, native ones as <c>module!export+offset</c> and managed ones by method.
	/// </summary>
	private static class CrashReport
	{
		const int Frames = 40;

		public static List<string> Describe( string path )
		{
			var lines = new List<string>();
			try
			{
				using var json = JsonDocument.Parse( File.ReadAllText( path ) );
				var root = json.RootElement;
				if ( root.TryGetProperty( "parameters", out var parameters ) && parameters.TryGetProperty( "ExceptionType", out var type ) )
					lines.Add( $"Exception type {type.GetString()}" );

				var threads = root.GetProperty( "payload" ).GetProperty( "threads" ).EnumerateArray().ToList();
				var crashed = threads.FirstOrDefault( t => Text( t, "crashed" ) == "true" );
				if ( crashed.ValueKind != JsonValueKind.Object )
				{
					lines.Add( $"{threads.Count} threads, none marked as the one that crashed" );
					return lines;
				}

				// The handler's own frames come first (createdump's wait, the runtime's signal handler); the crash is below them
				var frames = crashed.GetProperty( "stack_frames" ).EnumerateArray().ToList();
				lines.Add( $"Crashed thread {Text( crashed, "native_thread_id" )} of {threads.Count}, {frames.Count} frames:" );
				foreach ( var frame in frames.Take( Frames ) ) lines.Add( $"  {Frame( frame )}" );
				if ( frames.Count > Frames ) lines.Add( $"  ... {frames.Count - Frames} more" );
			}
			catch ( Exception e ) when ( e is IOException or JsonException or KeyNotFoundException or InvalidOperationException )
			{
				lines.Add( $"Unreadable: {e.Message}" );
			}

			return lines;
		}

		static string Frame( JsonElement frame )
		{
			if ( Text( frame, "method_name" ) is { } method ) return $"{method} ({Text( frame, "filename" )} +{Text( frame, "il_offset" )})";
			var module = Text( frame, "native_module" ) ?? "?";
			var name = Text( frame, "unmanaged_name" );
			return $"{module}!{name}+{Text( frame, "native_image_offset" )}";
		}

		static string Text( JsonElement element, string name ) => element.TryGetProperty( name, out var value ) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
	}

	/// <summary>
	/// This process's memory cgroup while the tests run (Linux, cgroup v2: a CI job's container): the most it held (and how much of
	/// that was processes' own memory rather than file cache), its limit, the machine's memory, and how many processes the kernel's
	/// OOM killer ended meanwhile. A test host the OOM killer ends leaves no crash report, and the test run only says the host
	/// crashed. Each test process is tagged (<see cref="Tag"/>) so the most memory each one held is known too: the OOM killer ends
	/// the largest, which isn't always the one that took the machine's memory.
	/// </summary>
	private sealed class TestMemory : IDisposable
	{
		const string Group = "/sys/fs/cgroup";

		/// <summary>The environment variable naming a test process's project (<see cref="TestProject.DisplayName"/>), which the hosts it starts inherit.</summary>
		public const string Tag = "SBOXBUILD_TEST_PROCESS";

		readonly Timer timer;
		readonly long? killsBefore;
		long peak, peakOwn;

		/// <summary>Processes seen, with the project they were tagged with (null for any other process).</summary>
		readonly Dictionary<int, string> tagged = new();

		/// <summary>The most resident memory any one process of each project held (VmHWM), in bytes.</summary>
		readonly Dictionary<string, long> peaks = new();

		TestMemory()
		{
			killsBefore = OomKills();
			timer = new Timer( _ => Sample(), null, TimeSpan.Zero, TimeSpan.FromSeconds( 1 ) );
		}

		public static TestMemory Start() => new();

		void Sample()
		{
			lock ( timer )
			{
				if ( Read( "memory.current" ) is long current ) peak = Math.Max( peak, current );
				if ( Stat( "anon" ) is long own ) peakOwn = Math.Max( peakOwn, own );
				if ( OperatingSystem.IsLinux() ) SampleProcesses();
			}
		}

		void SampleProcesses()
		{
			string[] folders;
			try
			{
				folders = Directory.GetDirectories( "/proc" );
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				return;
			}

			foreach ( var folder in folders )
			{
				if ( !int.TryParse( Path.GetFileName( folder ), out var pid ) ) continue;
				if ( !tagged.TryGetValue( pid, out var project ) ) tagged[pid] = project = TagOf( folder );
				if ( project is null || ResidentPeak( folder ) is not long resident ) continue;
				peaks[project] = Math.Max( peaks.GetValueOrDefault( project ), resident );
			}
		}

		static string TagOf( string folder )
		{
			try
			{
				const string prefix = Tag + "=";
				foreach ( var variable in File.ReadAllText( Path.Combine( folder, "environ" ) ).Split( '\0' ) )
				{
					if ( variable.StartsWith( prefix, StringComparison.Ordinal ) ) return variable[prefix.Length..];
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
			}

			return null;
		}

		static long? ResidentPeak( string folder )
		{
			try
			{
				foreach ( var line in File.ReadLines( Path.Combine( folder, "status" ) ) )
				{
					// "VmHWM:   123456 kB"
					if ( line.StartsWith( "VmHWM:", StringComparison.Ordinal ) && long.TryParse( line.AsSpan( 6 ).Trim().TrimEnd( "kB" ).Trim(), out var kb ) ) return kb * 1024;
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
			}

			return null;
		}

		/// <summary>The most memory any one process of the project held, as " (at most 2.9 GiB)"; empty where it isn't known.</summary>
		public string PeakOf( TestProject project )
		{
			Sample();
			lock ( timer ) return peaks.TryGetValue( project.DisplayName, out var bytes ) ? $", at most {Gib( bytes )} in one process" : "";
		}

		/// <summary>Whether the OOM killer has ended any process since the tests started.</summary>
		public bool AnyKilled => OomKills() is long kills && killsBefore is long before && kills > before;

		/// <summary>One line for the summary; null where there's no memory cgroup to read.</summary>
		public string Describe()
		{
			var kills = OomKills();
			if ( kills is null || killsBefore is null ) return null;
			Sample();
			long most, own;
			lock ( timer ) (most, own) = (peak, peakOwn);
			var limit = Read( "memory.max" ) is long max ? Gib( max ) : "none";
			var ownPart = own > 0 ? $" (processes' own memory at most {Gib( own )}, the rest file cache)" : "";
			var machine = MachineMemory() is long total ? $" on a machine with {Gib( total )}" : "";
			return $"Memory (this cgroup): at most {Gib( most )} while the tests ran{ownPart}, limit {limit}{machine}; the OOM killer ended {kills - killsBefore} processes meanwhile";
		}

		static string Gib( long bytes ) => $"{bytes / (double)(1L << 30):F1} GiB";

		static long? MachineMemory()
		{
			try
			{
				var line = File.ReadLines( "/proc/meminfo" ).FirstOrDefault( x => x.StartsWith( "MemTotal:", StringComparison.Ordinal ) );
				return line is not null && long.TryParse( line.AsSpan( 9 ).Trim().TrimEnd( "kB" ).Trim(), out var kb ) ? kb * 1024 : null;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				return null;
			}
		}

		/// <summary>A field of the cgroup's memory.stat, in bytes.</summary>
		static long? Stat( string name )
		{
			try
			{
				foreach ( var line in File.ReadLines( Path.Combine( Group, "memory.stat" ) ) )
				{
					if ( line.Length > name.Length && line.StartsWith( name, StringComparison.Ordinal ) && line[name.Length] == ' ' && long.TryParse( line.AsSpan( name.Length + 1 ), out var value ) ) return value;
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
			}

			return null;
		}

		static long? OomKills()
		{
			try
			{
				foreach ( var line in File.ReadLines( Path.Combine( Group, "memory.events" ) ) )
				{
					if ( line.StartsWith( "oom_kill ", StringComparison.Ordinal ) && long.TryParse( line.AsSpan( "oom_kill ".Length ), out var kills ) ) return kills;
				}
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
			}

			return null;
		}

		/// <summary>A cgroup file holding one number; null when it's missing or "max".</summary>
		static long? Read( string file )
		{
			try
			{
				return long.TryParse( File.ReadAllText( Path.Combine( Group, file ) ).Trim(), out var value ) ? value : null;
			}
			catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
			{
				return null;
			}
		}

		public void Dispose() => timer.Dispose();
	}
}
