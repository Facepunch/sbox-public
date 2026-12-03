using Borealis.Gpu;
using Borealis.Vulkan;
using System.Diagnostics;
using System.Threading;

namespace Borealis.Backend;

/// <summary>Content categories with separate shares of the device upload budget.</summary>
public enum UploadUse
{
	/// <summary>Model data and textures loaded whole with a model.</summary>
	Models,

	/// <summary>Meshlet ranges' indices and records (<see cref="Meshlets.MeshletStore"/>).</summary>
	Meshlets,

	/// <summary>Generated LOD chains' indices (<see cref="Lods.LodStore"/>).</summary>
	Lods,

	/// <summary>Streamed textures' mips (<see cref="TextureStreamer"/>).</summary>
	Textures,
}

/// <summary>
/// Limits per-frame uploads by category and in total. Tracks video memory, incoming images, staging and retirement for
/// texture streaming decisions.
/// </summary>
public sealed class UploadBudget
{
	const int Uses = 4;
	const int StagingFrames = 4;

	readonly Device gpu;
	readonly long[] shares = new long[Uses];
	readonly long[] spent = new long[Uses];
	readonly long[] total = new long[Uses];
	readonly long[] framesAtShare = new long[Uses];
	readonly long[] framesOverShare = new long[Uses];
	readonly long[] staging = new long[StagingFrames];
	int stagingAt;
	long frameLimit;
	long waitTicksAtFrame;

	/// <summary>Track upload and memory budgets for <paramref name="gpu"/>.</summary>
	public UploadBudget( Device gpu ) => this.gpu = gpu;

	/// <summary>Combined per-frame byte limit, or zero for the sum of the shares. Uploads consume it in submission order.</summary>
	public long FrameBytes { get; set; }

	/// <summary>Minimum video memory headroom in bytes. The budget reserves at least a tenth of the heap budget.</summary>
	public long HeadroomBytes { get; set; } = 256L << 20;

	/// <summary>Frames begun so far.</summary>
	public long Frames { get; private set; }

	/// <summary>Budget of the largest device-local heap in bytes, sampled at frame start.</summary>
	public long VideoBudget { get; private set; }

	/// <summary>Estimated bytes used in the largest device-local heap at frame start.</summary>
	public long VideoUsed { get; private set; }

	/// <summary>Bytes available in the largest device-local heap after use and headroom at frame start.</summary>
	public long VideoRoom { get; private set; }

	/// <summary>Peak bytes used in the largest device-local heap since <see cref="ResetPeak"/>, including allocations between frames.</summary>
	public long PeakVideoUsed => gpu.PeakDeviceLocalUsed;

	/// <summary>Bytes in worker-created images awaiting upload and replacement images awaiting a swap.</summary>
	public long IncomingBytes => gpu.ReplacingBytes + HeldIncomingBytes;

	long heldStaging, heldIncoming;

	/// <summary>Bytes of staging buffers workers filled that wait for their upload (<see cref="Hold"/>).</summary>
	public long HeldStagingBytes => Interlocked.Read( ref heldStaging );

	/// <summary>Bytes of images workers made that wait for their upload or swap (<see cref="Hold"/>).</summary>
	public long HeldIncomingBytes => Interlocked.Read( ref heldIncoming );

	/// <summary>
	/// Account for staging and image bytes without checking the limit. Pass negative deltas to adjust a reservation to its
	/// actual size.
	/// </summary>
	public void Hold( long staging, long incoming )
	{
		if ( staging != 0 ) Interlocked.Add( ref heldStaging, staging );
		if ( incoming != 0 ) Interlocked.Add( ref heldIncoming, incoming );
	}

	/// <summary>Release staging and image bytes accounted for by <see cref="Hold"/> or <see cref="TryHold"/>.</summary>
	public void Release( long staging, long incoming ) => Hold( -staging, -incoming );

	/// <summary>Combined staging and image byte limit for worker reservations. The first reservation may exceed the limit.</summary>
	public long HeldLimitBytes { get; set; } = 1L << 30;

	/// <summary>Number of refused worker reservations.</summary>
	public long HoldsRefused => Interlocked.Read( ref holdsRefused );

	/// <summary>Peak combined bytes held by worker reservations.</summary>
	public long PeakHeldBytes => Interlocked.Read( ref peakHeld );

	long holdsRefused, peakHeld;
	readonly object holding = new();

	/// <summary>
	/// Reserve bytes before a worker allocates staging or images. An empty budget admits one oversized reservation. Adjust
	/// with <see cref="Hold"/> and release after upload, swap or discard.
	/// </summary>
	public bool TryHold( long staging, long incoming )
	{
		lock ( holding )
		{
			var held = HeldStagingBytes + HeldIncomingBytes;
			if ( held > 0 && held + staging + incoming > HeldLimitBytes )
			{
				holdsRefused++;
				return false;
			}

			Hold( staging, incoming );
			if ( held + staging + incoming > peakHeld ) peakHeld = held + staging + incoming;
			return true;
		}
	}

	/// <summary>Bytes in images awaiting replacement and resources awaiting GPU retirement.</summary>
	public long RetiringBytes => gpu.ReplacedBytes + gpu.RetiringBytes;

	/// <summary>Estimated staging bytes held by workers or charged to frames that may still be in flight.</summary>
	public long StagingBytes
	{
		get
		{
			var bytes = HeldStagingBytes;
			var frames = Math.Clamp( gpu.FramesInFlight + 1, 1, StagingFrames );
			for ( int i = 0; i < frames; i++ ) bytes += Interlocked.Read( ref staging[(stagingAt - i + StagingFrames) % StagingFrames] );
			return bytes;
		}
	}

	/// <summary>Milliseconds spent waiting for the GPU during the last frame, excluding presentation.</summary>
	public double QueueWaitMs { get; private set; }

	/// <summary>Reset per-frame spending and sample video memory on the frame thread before setting shares or uploading.</summary>
	public void BeginFrame()
	{
		Frames++;
		for ( int i = 0; i < Uses; i++ )
		{
			var was = Interlocked.Read( ref spent[i] );
			if ( shares[i] > 0 && was >= shares[i] ) framesAtShare[i]++;
			if ( was > shares[i] ) framesOverShare[i]++;
			Interlocked.Exchange( ref spent[i], 0 );
		}

		stagingAt = (stagingAt + 1) % StagingFrames;
		Interlocked.Exchange( ref staging[stagingAt], 0 );

		var (used, budget) = gpu.DeviceLocalMemory();
		VideoBudget = budget;
		VideoUsed = used;
		VideoRoom = budget - used - Math.Max( HeadroomBytes, budget / 10 );

		var waited = gpu.QueueWaitTicks;
		QueueWaitMs = (waited - waitTicksAtFrame) * 1000.0 / Stopwatch.Frequency;
		waitTicksAtFrame = waited;
	}

	/// <summary>Start a new peak video memory measurement.</summary>
	public void ResetPeak() => gpu.ResetPeakDeviceLocal();

	/// <summary>Per-frame upload share in bytes for <paramref name="use"/>.</summary>
	public long Share( UploadUse use ) => shares[(int)use];

	/// <summary>Set the per-frame byte share for <paramref name="use"/> until it is changed again.</summary>
	public void SetShare( UploadUse use, long bytes )
	{
		shares[(int)use] = Math.Max( bytes, 0 );
		var sum = shares[0] + shares[1] + shares[2] + shares[3];
		frameLimit = FrameBytes > 0 ? Math.Min( FrameBytes, sum ) : sum;
	}

	/// <summary>Bytes remaining under both the category share and the combined frame limit.</summary>
	public long Room( UploadUse use )
	{
		var all = FrameSpent;
		return Math.Max( Math.Min( shares[(int)use] - Interlocked.Read( ref spent[(int)use] ), frameLimit - all ), 0 );
	}

	/// <summary>Bytes uploaded across all categories this frame.</summary>
	public long FrameSpent
	{
		get
		{
			long all = 0;
			for ( int i = 0; i < Uses; i++ ) all += Interlocked.Read( ref spent[i] );
			return all;
		}
	}

	/// <summary>
	/// Check whether an indivisible upload fits after the category's uncharged <paramref name="pending"/> bytes. A unit
	/// larger than its share or the frame limit may start in an empty frame.
	/// </summary>
	public bool Admits( UploadUse use, long pending, long bytes )
	{
		if ( pending + bytes <= Room( use ) ) return true;
		return pending == 0 && FrameSpent == 0 && bytes > Math.Min( shares[(int)use], frameLimit );
	}

	/// <summary>Number of frames in which the total bytes charged to this category exceeded its share.</summary>
	public long FramesOverShare( UploadUse use ) => framesOverShare[(int)use];

	/// <summary>Whether <paramref name="use"/> may upload more this frame.</summary>
	public bool HasRoom( UploadUse use ) => Room( use ) > 0;

	/// <summary>Count <paramref name="bytes"/> uploaded for <paramref name="use"/> this frame. Any thread.</summary>
	public void Charge( UploadUse use, long bytes )
	{
		if ( bytes <= 0 ) return;
		Interlocked.Add( ref spent[(int)use], bytes );
		Interlocked.Add( ref total[(int)use], bytes );
		Interlocked.Add( ref staging[stagingAt], bytes );
	}

	/// <summary>Bytes <paramref name="use"/> has uploaded this frame.</summary>
	public long Spent( UploadUse use ) => Interlocked.Read( ref spent[(int)use] );

	/// <summary>Bytes <paramref name="use"/> has uploaded so far.</summary>
	public long Uploaded( UploadUse use ) => Interlocked.Read( ref total[(int)use] );

	/// <summary>Frames in which uploads reached or exceeded the category share.</summary>
	public long FramesAtShare( UploadUse use ) => framesAtShare[(int)use];

	/// <summary>Upload, video memory and queue-wait statistics for logs and probes.</summary>
	public override string ToString()
	{
		const int MiB = 1 << 20;
		return $"uploaded models {Uploaded( UploadUse.Models ) / MiB} MiB ({FramesAtShare( UploadUse.Models )} frames at share, {FramesOverShare( UploadUse.Models )} over), meshlets {Uploaded( UploadUse.Meshlets ) / MiB} ({FramesAtShare( UploadUse.Meshlets )}, {FramesOverShare( UploadUse.Meshlets )}), "
			+ $"lods {Uploaded( UploadUse.Lods ) / MiB} ({FramesAtShare( UploadUse.Lods )}, {FramesOverShare( UploadUse.Lods )}), textures {Uploaded( UploadUse.Textures ) / MiB} ({FramesAtShare( UploadUse.Textures )}, {FramesOverShare( UploadUse.Textures )}); "
			+ $"video used {VideoUsed / MiB} of {VideoBudget / MiB} MiB (peak {PeakVideoUsed / MiB}), room {VideoRoom / MiB}, incoming {IncomingBytes / MiB}, staging {StagingBytes / MiB}, retiring {RetiringBytes / MiB}; held ahead at most {PeakHeldBytes / MiB} MiB, {HoldsRefused} refused; "
			+ $"queue waits {gpu.QueueWaitTicks * 1000.0 / Stopwatch.Frequency:F1} ms (replacement {Ms( QueueWaitReason.Replacement ):F1}, relocation {Ms( QueueWaitReason.Relocation ):F1}, upload {Ms( QueueWaitReason.Upload ):F1}, caller {Ms( QueueWaitReason.Caller ):F1}, present {Ms( QueueWaitReason.Present ):F1}, drain {Ms( QueueWaitReason.Drain ):F1})";
	}

	double Ms( QueueWaitReason reason ) => gpu.QueueWaitTicksFor( reason ) * 1000.0 / Stopwatch.Frequency;
}
