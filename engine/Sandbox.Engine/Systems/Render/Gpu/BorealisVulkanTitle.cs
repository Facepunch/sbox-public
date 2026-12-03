using Borealis.Backend;
using Sandbox.Rendering;
using System.Diagnostics;

namespace Sandbox;

/// <summary>
/// Accumulates frame statistics and refreshes the window title four times per second. The game window passes the reusable
/// text buffer directly to SDL.
/// </summary>
internal sealed class BorealisVulkanTitle( string device = "Borealis.Vulkan" )
{
	const double Interval = 0.25;

	readonly System.Text.StringBuilder text = new( 256 );
	long since = Stopwatch.GetTimestamp();
	int frames, gpuFrames;
	double gpuMs;
	ManagedFrameCounters sum;

	/// <summary>Count a frame the game window presented, from its last frame's counters.</summary>
	public void Frame( BorealisVulkanWindow window, BorealisVulkanRenderBackend backend, string name, Action<System.Text.StringBuilder> setTitle )
		=> Frame( name, ManagedSceneRendering.LastFrame, window.GpuFrameMs, backend.Services, window.CameraPosition, setTitle );

	/// <summary>Passes the reusable title buffer to <paramref name="setTitle"/> when the update interval elapses.</summary>
	public void Frame( string name, in ManagedFrameCounters counters, double? gpu, BackendDevice services, Vector3? camera, Action<System.Text.StringBuilder> setTitle )
	{
		if ( Update( name, counters, gpu, services, camera ) )
			setTitle( text );
	}

	/// <summary>Accumulates a presented frame and publishes the title string every <see cref="Interval"/> seconds.</summary>
	public void Frame( string name, in ManagedFrameCounters counters, double? gpu, BackendDevice services, Vector3? camera, Action<string> setTitle )
	{
		if ( Update( name, counters, gpu, services, camera ) )
			setTitle( text.ToString() );
	}

	bool Update( string name, in ManagedFrameCounters counters, double? gpu, BackendDevice services, Vector3? camera )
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
		if ( seconds < Interval ) return false;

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
		return true;
	}
}
