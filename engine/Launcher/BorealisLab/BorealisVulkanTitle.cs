using Borealis.Backend;
using Sandbox.Rendering;
using System.Diagnostics;

namespace Sandbox.BorealisLab;

/// <summary>
/// Accumulates frame statistics and refreshes the lab window title four times per second.
/// </summary>
internal sealed class BorealisVulkanTitle( string device = "Borealis.Vulkan" )
{
	const double Interval = 0.25;

	readonly System.Text.StringBuilder text = new( 256 );
	long since = Stopwatch.GetTimestamp();
	int frames, gpuFrames;
	double gpuMs;
	ManagedFrameCounters sum;

	/// <summary>Accumulates a presented frame and publishes the title string every <see cref="Interval"/> seconds.</summary>
	public void Frame( string name, in ManagedFrameCounters counters, double? gpu, BackendDevice services, Vector3? camera, Action<string> setTitle )
	{
		frames++;
		sum.Add( counters );
		if ( gpu is { } ms && !double.IsNaN( ms ) )
		{
			gpuMs += ms;
			gpuFrames++;
		}

		var now = Stopwatch.GetTimestamp();
		var seconds = Stopwatch.GetElapsedTime( since, now ).TotalSeconds;
		if ( seconds < Interval ) return;

		text.Clear();
		text.Append( $"{name} on {device} | {frames / seconds:0} fps" );

		// Borealis's frames' main thread phases, per frame, where it rendered any
		if ( sum.Renders > 0 )
			text.Append( $" | sync {sum.SyncMs / frames:0.00}, collect {sum.CollectMs / frames:0.00}, prepare {sum.PrepareMs / frames:0.00}, setup {sum.SetupMs / frames:0.00}, record {sum.RecordMs / frames:0.00}, submit {sum.SubmitMs / frames:0.00} ms" );

		if ( gpuFrames > 0 ) text.Append( $" | gpu {gpuMs / gpuFrames:0.00} ms" );

		if ( sum.Renders > 0 )
			text.Append( $" | {sum.Objects / frames:N0} objects, {sum.ObjectsVisible / frames:N0} visible, {sum.TotalDraws / frames:N0} draws" );

		if ( services is not null )
		{
			text.Append( services.GpuDriven ? services.GpuDrivenVisibility ? " | gpu-driven, visibility" : " | gpu-driven" : " | cpu-driven" );
			if ( services.StreamingStats is { } streaming ) text.Append( $" | textures {streaming.Resident >> 20} of {streaming.Wanted >> 20} MiB, {streaming.Building} building" );
		}

		if ( camera is { } at ) text.Append( $" | ({at.x:0}, {at.y:0}, {at.z:0})" );

		since = now;
		frames = 0;
		gpuFrames = 0;
		gpuMs = 0;
		sum = default;
		setTitle( text.ToString() );
	}
}
