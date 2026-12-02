using System.IO;
using System.Linq;
using Sandbox.ShaderCompiler;

namespace Borealis.Backend;

/// <summary>
/// Records runtime shader compilations and their duration by cause. <see cref="Engine"/> identifies engine shaders
/// missed by the offline build.
/// </summary>
public static class RuntimeShaderCompiles
{
	static readonly object gate = new();
	static readonly int[] counts = new int[4];
	static readonly double[] milliseconds = new double[4];
	static int failed;
	static readonly List<RuntimeCompile> all = new();
	static readonly List<string> engineFolders = new();

	/// <summary>How a cause reads in the log and the stats.</summary>
	public static string Describe( RuntimeCompileCause cause ) => cause switch
	{
		RuntimeCompileCause.NoCompiled => "no _c",
		RuntimeCompileCause.Stale => "stale _c",
		RuntimeCompileCause.EmbeddedSource => "embedded source",
		RuntimeCompileCause.MissingVariant => "missing variant",
		_ => cause.ToString(),
	};

	/// <summary>Records the compile and writes one diagnostic to <paramref name="log"/>.</summary>
	public static void Record( RuntimeCompile compile, Action<string> log )
	{
		lock ( gate )
		{
			counts[(int)compile.Cause]++;
			milliseconds[(int)compile.Cause] += compile.Milliseconds;
			if ( compile.Failed ) failed++;
			all.Add( compile );
		}

		log?.Invoke( IsEngine( compile ) ? $"{Line( compile )} (an engine shader: build-shaders didn't cover {compile.Path})" : Line( compile ) );
	}

	/// <summary>The log line for one compile.</summary>
	public static string Line( RuntimeCompile compile ) =>
		$"Borealis.Vulkan: run-time shader compile: {compile.What} ({Describe( compile.Cause )}) in {compile.Milliseconds:F0} ms{(compile.Failed ? ", failed" : "")}";

	/// <summary>Compiles so far with <paramref name="cause"/>, and their wall time.</summary>
	public static (int Count, double Milliseconds) Of( RuntimeCompileCause cause )
	{
		lock ( gate ) return (counts[(int)cause], milliseconds[(int)cause]);
	}

	/// <summary>Every compile so far, in the order they ended.</summary>
	public static RuntimeCompile[] All
	{
		get
		{
			lock ( gate ) return [.. all];
		}
	}

	/// <summary>Registers a folder of engine shaders for offline build coverage reporting.</summary>
	public static void AddEngineFolder( string folder )
	{
		if ( string.IsNullOrEmpty( folder ) ) return;
		folder = Path.TrimEndingDirectorySeparator( Path.GetFullPath( folder ) ) + Path.DirectorySeparatorChar;
		lock ( gate )
		{
			if ( !engineFolders.Contains( folder, StringComparer.OrdinalIgnoreCase ) ) engineFolders.Add( folder );
		}
	}

	/// <summary>Checks for a path in a registered engine shader folder and excludes embedded source compiles.</summary>
	public static bool IsEngine( RuntimeCompile compile )
	{
		if ( compile.Cause == RuntimeCompileCause.EmbeddedSource || string.IsNullOrEmpty( compile.Path ) ) return false;
		var path = Path.GetFullPath( compile.Path );
		lock ( gate ) return engineFolders.Exists( f => path.StartsWith( f, StringComparison.OrdinalIgnoreCase ) );
	}

	/// <summary>Runtime compiles of engine shaders missed by the offline build.</summary>
	public static RuntimeCompile[] Engine => All.Where( IsEngine ).ToArray();

	/// <summary>Compiles so far.</summary>
	public static int Total
	{
		get
		{
			lock ( gate ) return counts.Sum();
		}
	}

	/// <summary>One line for the game's stats: the total, its time, and the count by cause.</summary>
	public static string Summary()
	{
		lock ( gate )
		{
			var causes = string.Join( ", ", Enum.GetValues<RuntimeCompileCause>().Select( c => $"{Describe( c )} {counts[(int)c]}" ) );
			var engine = all.Count( IsEngine );
			return $"Run-time shader compiles: {counts.Sum()} in {milliseconds.Sum():F0} ms ({causes}{(failed > 0 ? $", {failed} failed" : "")}){(engine > 0 ? $", {engine} of engine shaders" : "")}";
		}
	}

	/// <summary>Clears recorded compiles, counts and timings.</summary>
	public static void Reset()
	{
		lock ( gate )
		{
			Array.Clear( counts );
			Array.Clear( milliseconds );
			failed = 0;
			all.Clear();
		}
	}
}
