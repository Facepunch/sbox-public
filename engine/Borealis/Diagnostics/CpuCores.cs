using System.IO;
using System.Runtime.InteropServices;

namespace Borealis;

/// <summary>
/// Count physical cores available to the process for worker pool sizing. <see cref="Environment.ProcessorCount"/> includes SMT siblings.
/// </summary>
internal static class CpuCores
{
	/// <summary>Physical cores, or 0 where they aren't known (neither Windows nor Linux, or the query failed).</summary>
	public static int Physical { get; } = Count();

	static int Count()
	{
		try
		{
			if ( OperatingSystem.IsWindows() ) return CountWindows();
			if ( OperatingSystem.IsLinux() ) return CountLinux( "/sys/devices/system/cpu", AllowedLinux() );
		}
		catch ( Exception e ) when ( e is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException or FormatException )
		{
		}

		return 0;
	}

	static unsafe int CountWindows()
	{
		// Processors of the process's group it may run on; cores of other groups (over 64 processors) all count
		ulong allowed = GetProcessAffinityMask( GetCurrentProcess(), out var mask, out _ ) && mask != 0 ? (ulong)mask : ulong.MaxValue;

		uint length = 0;
		GetLogicalProcessorInformationEx( RelationProcessorCore, null, ref length );
		if ( length == 0 ) return 0;
		var buffer = new byte[length];
		fixed ( byte* start = buffer )
		{
			if ( !GetLogicalProcessorInformationEx( RelationProcessorCore, start, ref length ) ) return 0;

			// SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX records: Relationship (int), Size (uint), then PROCESSOR_RELATIONSHIP:
			// Flags, EfficiencyClass, 20 reserved bytes, GroupCount (ushort) at 30, GROUP_AFFINITY { Mask (8), Group (2), 6 } at 32
			var cores = 0;
			for ( uint offset = 0; offset + 8 <= length; )
			{
				var size = *(uint*)(start + offset + 4);
				if ( size == 0 ) break;
				if ( *(int*)(start + offset) == RelationProcessorCore )
				{
					var record = start + offset;
					var inGroup = size >= 48 && *(ushort*)(record + 30) > 0;
					var coreMask = inGroup ? *(ulong*)(record + 32) : 0;
					var group = inGroup ? *(ushort*)(record + 40) : 0;
					if ( !inGroup || group != 0 || (coreMask & allowed) != 0 ) cores++;
				}

				offset += size;
			}

			return cores;
		}
	}

	/// <summary>
	/// Cores under a Linux <c>/sys/devices/system/cpu</c> (<paramref name="root"/>) among the <paramref name="allowed"/> CPUs:
	/// the distinct sets of SMT siblings (<c>topology/core_cpus_list</c>, or <c>thread_siblings_list</c> on older kernels).
	/// 0 when the topology isn't there.
	/// </summary>
	internal static int CountLinux( string root, IEnumerable<int> allowed )
	{
		var cores = new HashSet<string>();
		foreach ( var cpu in allowed )
		{
			var topology = Path.Combine( root, $"cpu{cpu}", "topology" );
			var siblings = Path.Combine( topology, "core_cpus_list" );
			if ( !File.Exists( siblings ) ) siblings = Path.Combine( topology, "thread_siblings_list" );
			if ( !File.Exists( siblings ) ) return 0;
			cores.Add( File.ReadAllText( siblings ).Trim() );
		}

		return cores.Count;
	}

	/// <summary>The CPUs this process may run on, from <c>/proc/self/status</c>'s <c>Cpus_allowed_list</c>, else every online one.</summary>
	static IEnumerable<int> AllowedLinux()
	{
		foreach ( var line in File.ReadLines( "/proc/self/status" ) )
		{
			if ( line.StartsWith( "Cpus_allowed_list:", StringComparison.Ordinal ) ) return CpuList( line["Cpus_allowed_list:".Length..] );
		}

		return CpuList( File.ReadAllText( "/sys/devices/system/cpu/online" ) );
	}

	/// <summary>A Linux CPU list (<c>0-3,8,10-11</c>) as CPU numbers.</summary>
	internal static List<int> CpuList( string list )
	{
		var cpus = new List<int>();
		foreach ( var part in list.Split( ',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries ) )
		{
			var dash = part.IndexOf( '-' );
			var first = int.Parse( dash < 0 ? part : part[..dash] );
			var last = dash < 0 ? first : int.Parse( part[(dash + 1)..] );
			for ( var cpu = first; cpu <= last; cpu++ ) cpus.Add( cpu );
		}

		return cpus;
	}

	const int RelationProcessorCore = 0;

	[DllImport( "kernel32.dll", SetLastError = true )]
	[return: MarshalAs( UnmanagedType.Bool )]
	static extern unsafe bool GetLogicalProcessorInformationEx( int relationship, byte* buffer, ref uint length );

	[DllImport( "kernel32.dll" )]
	static extern nint GetCurrentProcess();

	[DllImport( "kernel32.dll", SetLastError = true )]
	[return: MarshalAs( UnmanagedType.Bool )]
	static extern bool GetProcessAffinityMask( nint process, out nuint processMask, out nuint systemMask );
}
