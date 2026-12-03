using System.Threading;

namespace Borealis.Backend;

/// <summary>Measures model draw recording across threads. A bind changes material or mode relative to the previous draw in the same context.</summary>
public sealed class DrawTimings
{
	/// <summary>Draws timed, and of those, binds.</summary>
	public long Draws, Binds;

	/// <summary>Stopwatch ticks in binds and in the other draws.</summary>
	public long BindTicks, DrawTicks;

	/// <summary>Total component draws in multi-draws.</summary>
	public long IndirectDraws;

	/// <summary>Same-material draws that changed object attributes, lightmaps or light probes, and their elapsed ticks. These ticks are counted separately from <see cref="DrawTicks"/>.</summary>
	public long ObjectChanges, ObjectChangeTicks;

	/// <summary>GPU-driven batches, pipeline buckets, recorded multi-draws and fragments.</summary>
	public long GpuDrivenBatches, GpuDrivenBuckets, GpuDrivenMultiDraws, GpuDrivenFragments;

	internal void AddGpuDriven( int batches, int buckets, int multiDraws, int fragments )
	{
		Interlocked.Add( ref GpuDrivenBatches, batches );
		Interlocked.Add( ref GpuDrivenBuckets, buckets );
		Interlocked.Add( ref GpuDrivenMultiDraws, multiDraws );
		Interlocked.Add( ref GpuDrivenFragments, fragments );
	}

	/// <summary>Draws that recorded nothing (no variant, no shader, or a way the backend can't draw yet), by material.</summary>
	public Dictionary<string, int> Failed { get; } = new();

	/// <summary>The same by material and the mode drawn (its token: <see cref="BackendContext.ModeNameOf"/> names it).</summary>
	public Dictionary<(string Material, uint Mode), int> FailedModes { get; } = new();

	internal void Fail( string material, uint mode )
	{
		lock ( Failed )
		{
			material ??= "(none)";
			Failed[material] = Failed.GetValueOrDefault( material ) + 1;
			FailedModes[(material, mode)] = FailedModes.GetValueOrDefault( (material, mode) ) + 1;
		}
	}

	internal void Add( long ticks, bool bind, bool drawn, bool objectChange = false )
	{
		if ( !drawn ) return;
		Interlocked.Increment( ref Draws );
		if ( bind )
		{
			Interlocked.Increment( ref Binds );
			Interlocked.Add( ref BindTicks, ticks );
		}
		else if ( objectChange )
		{
			Interlocked.Increment( ref ObjectChanges );
			Interlocked.Add( ref ObjectChangeTicks, ticks );
		}
		else
		{
			Interlocked.Add( ref DrawTicks, ticks );
		}
	}

	internal void AddIndirect( int draws ) => Interlocked.Add( ref IndirectDraws, draws );

	/// <summary>Nanoseconds a bind (a draw that changed material) took, on average.</summary>
	public double NanosecondsPerBind => Binds == 0 ? 0 : BindTicks * 1e9 / System.Diagnostics.Stopwatch.Frequency / Binds;

	/// <summary>Nanoseconds a draw of the same material and object attributes again took.</summary>
	public double NanosecondsPerRepeat => Draws == Binds + ObjectChanges ? 0 : DrawTicks * 1e9 / System.Diagnostics.Stopwatch.Frequency / (Draws - Binds - ObjectChanges);

	/// <summary>Nanoseconds a draw of the same material with other object attributes took.</summary>
	public double NanosecondsPerObjectChange => ObjectChanges == 0 ? 0 : ObjectChangeTicks * 1e9 / System.Diagnostics.Stopwatch.Frequency / ObjectChanges;

	/// <summary>Nanoseconds per draw over all of them.</summary>
	public double NanosecondsPerDraw => Draws == 0 ? 0 : (BindTicks + DrawTicks + ObjectChangeTicks) * 1e9 / System.Diagnostics.Stopwatch.Frequency / Draws;

	/// <summary>Start counting again (not while anything records).</summary>
	public void Reset()
	{
		Draws = Binds = BindTicks = DrawTicks = IndirectDraws = ObjectChanges = ObjectChangeTicks = 0;
		GpuDrivenBatches = GpuDrivenBuckets = GpuDrivenMultiDraws = GpuDrivenFragments = 0;
		lock ( Failed )
		{
			Failed.Clear();
			FailedModes.Clear();
		}
	}
}
