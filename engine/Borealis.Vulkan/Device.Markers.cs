using System.Runtime.CompilerServices;
using System.Threading;

namespace Borealis.Vulkan;

/// <summary>
/// AMD buffer markers use two host-memory words per list to track the last marker reached and the last one whose
/// preceding work completed. NVIDIA checkpoints record progress in the driver.
/// </summary>
public sealed unsafe partial class Device
{
	// When the ring wraps, a pending list can still write to its reused slot.
	const int MarkerSlots = 4096;

	bool bufferMarkers;
	BufferHandle markerBuffer;
	uint* markerWords;
	ulong markerVkBuffer;
	long nextMarkerSlot;
	readonly MarkerTrail[] markerTrails = new MarkerTrail[MarkerSlots];

	// Store a fixed number of names per slot to avoid allocating during recording.
	const int NamedMarkers = 128;
	string[] markerNames;

	/// <summary>
	/// The recording thread counts every marker and publishes the first 128 names before their corresponding counts.
	/// </summary>
	sealed class MarkerTrail
	{
		public string List;
		public int Count;

		// Id distinguishes successive users of the same slot. Queue and Value are set at submission and read by loss reports.
		public long Id;
		public ulong Frame;
		public QueueType Queue;
		public ulong Value;
		public bool Submitted;

		public int PipelineCount;
	}

	// Number of recently bound pipeline names retained per slot.
	const int PipelinesKept = 8;
	string[] markerPipelines;

	internal void NotePipeline( int slot, string name )
	{
		var trail = markerTrails[slot];
		markerPipelines[slot * PipelinesKept + (trail.PipelineCount & (PipelinesKept - 1))] = name;
		trail.PipelineCount++;
	}

	/// <summary>The pipelines a slot's list bound, oldest first, the last <see cref="PipelinesKept"/>: "a, b (12 bound)".</summary>
	internal string DescribePipelines( int slot )
	{
		var trail = markerTrails[slot];
		var count = Volatile.Read( ref trail.PipelineCount );
		if ( count == 0 ) return null;
		var names = new List<string>();
		for ( var i = Math.Max( count - PipelinesKept, 0 ); i < count; i++ ) names.Add( markerPipelines[slot * PipelinesKept + (i & (PipelinesKept - 1))] ?? "(unnamed)" );
		return $"{string.Join( ", ", names )}{(count > PipelinesKept ? $" (the last {PipelinesKept} of {count} bound)" : "")}";
	}

	string MarkerName( int slot, uint n ) => n > NamedMarkers ? "(unnamed)" : markerNames[slot * NamedMarkers + (int)n - 1];

	/// <summary>Whether lists write progress markers: into host memory (VK_AMD_buffer_marker), as NVIDIA checkpoints, or both.</summary>
	internal bool ProgressMarkers => markerNames != null;

	/// <summary>Whether markers are written into host memory (VK_AMD_buffer_marker), which says how far the GPU got in each list.</summary>
	internal bool MarkerWords => markerWords != null;

	/// <summary>Whether markers are NVIDIA checkpoints too (VK_NV_device_diagnostic_checkpoints): the last each GPU stage reached.</summary>
	internal bool Checkpoints => checkpoints && markerNames != null;

	bool checkpoints;

	bool passMarkers;

	/// <summary>Whether labels write progress markers too (<see cref="DeviceOptions.PassProgressMarkers"/>), not just lists' ends.</summary>
	internal bool PassMarkers => passMarkers && ProgressMarkers;

	/// <summary>
	/// Whether a device of this vendor writes progress markers with VK_AMD_buffer_marker. Only AMD's own drivers are trusted with it:
	/// other vendors advertise it too, and Intel Arc drivers fault inside vkCmdWriteBufferMarkerAMD.
	/// </summary>
	internal static bool UsesBufferMarkers( uint vendorId ) => vendorId == 0x1002;

	/// <summary>
	/// Whether a device of this vendor writes progress markers with VK_NV_device_diagnostic_checkpoints. Only NVIDIA's own drivers are trusted with it:
	/// Intel Arc drivers advertise it and fault inside vkCmdSetCheckpointNV.
	/// </summary>
	internal static bool UsesCheckpoints( uint vendorId ) => vendorId == 0x10DE;

	void CreateMarkers( bool requested )
	{
		var words = bufferMarkers && Vk.vkCmdWriteBufferMarkerAMD != null;
		if ( requested )
		{
			var mechanism = words ? "VK_AMD_buffer_marker" : checkpoints ? "VK_NV_device_diagnostic_checkpoints" : "none";
			message?.Invoke( new DeviceMessage( MessageSeverity.Info, "Borealis.Vulkan.Markers", $"Progress markers use {mechanism}" ) );
		}
		if ( !words && !checkpoints ) return;
		if ( words )
		{
			markerBuffer = CreateBuffer( new BufferInfo { Size = MarkerSlots * 8, Memory = MemoryLocation.Readback, Name = "Progress markers" } );
			markerWords = (uint*)Unsafe.AsPointer( ref Map( markerBuffer )[0] );
			markerVkBuffer = Get( markerBuffer ).Buffer;
			new Span<uint>( markerWords, MarkerSlots * 2 ).Clear();
		}

		for ( int i = 0; i < MarkerSlots; i++ ) markerTrails[i] = new MarkerTrail();
		markerNames = new string[MarkerSlots * NamedMarkers];
		markerPipelines = new string[MarkerSlots * PipelinesKept];
	}

	/// <summary>Lists that took a marker slot so far, and those of them submitted.</summary>
	internal long MarkerLists => Volatile.Read( ref nextMarkerSlot );

	long markerListsSubmitted;

	/// <summary>Records the queue and timeline value a list was submitted with, so loss reports can tell unsubmitted and finished lists apart.</summary>
	internal void MarkerListSubmitted( int slot, QueueType queue, ulong value )
	{
		if ( slot < 0 ) return;
		var trail = markerTrails[slot];
		trail.Queue = queue;
		trail.Value = value;
		Volatile.Write( ref trail.Submitted, true );
		Interlocked.Increment( ref markerListsSubmitted );
	}

	/// <summary>The next slot for a list beginning, cleared.</summary>
	internal int TakeMarkerSlot( string list )
	{
		var id = Interlocked.Increment( ref nextMarkerSlot );
		var slot = (int)(id % MarkerSlots);
		if ( markerWords != null )
		{
			Volatile.Write( ref markerWords[slot * 2], 0 );
			Volatile.Write( ref markerWords[slot * 2 + 1], 0 );
		}

		var trail = markerTrails[slot];
		trail.List = list;
		trail.Frame = FrameNumber;
		trail.Submitted = false;
		trail.PipelineCount = 0;
		Volatile.Write( ref trail.Count, 0 );
		Volatile.Write( ref trail.Id, id );

		return slot;
	}

	/// <summary>Record marker <paramref name="name"/> in <paramref name="list"/>'s slot.</summary>
	internal void WriteMarker( nint list, int slot, string name )
	{
		var trail = markerTrails[slot];
		var number = (uint)trail.Count + 1;
		if ( number <= NamedMarkers ) markerNames[slot * NamedMarkers + (int)number - 1] = name;
		Volatile.Write( ref trail.Count, (int)number );

		// VK_PIPELINE_STAGE_TOP_OF_PIPE_BIT as the front end reaches it, VK_PIPELINE_STAGE_BOTTOM_OF_PIPE_BIT once the work before it is done
		if ( markerWords != null )
		{
			Vk.vkCmdWriteBufferMarkerAMD( list, 0x1, markerVkBuffer, (ulong)slot * 8, number );
			Vk.vkCmdWriteBufferMarkerAMD( list, 0x2000, markerVkBuffer, (ulong)slot * 8 + 4, number );
		}

		// The checkpoint's data is the slot and the marker's number, never a pointer: nothing has to outlive the list
		if ( checkpoints ) Vk.vkCmdSetCheckpointNV( list, (void*)(((ulong)(uint)slot << 32) | number) );
	}

	/// <summary>Set a slot's words as a GPU that stopped in its list leaves them (tests).</summary>
	internal void SetMarkerProgress( int slot, uint reached, uint done )
	{
		if ( markerWords == null ) return;
		Volatile.Write( ref markerWords[slot * 2], reached );
		Volatile.Write( ref markerWords[slot * 2 + 1], done );
	}

	/// <summary>How many markers a slot's list has recorded (tests).</summary>
	internal int MarkerCount( int slot ) => Volatile.Read( ref markerTrails[slot].Count );

	/// <summary>Whether the GPU started a slot's list but didn't finish it: past its first marker, short of its last.</summary>
	internal bool MarkersPartway( int slot )
	{
		if ( !MarkerWords || slot < 0 ) return false;
		var done = Volatile.Read( ref markerWords[slot * 2 + 1] );
		var reached = Volatile.Read( ref markerWords[slot * 2] );
		return reached > 0 && done < Volatile.Read( ref markerTrails[slot].Count );
	}

	/// <summary>How far the GPU got in a slot's list: "reached 12/40, done 11/40 (after 'Opaque Forward', in 'Static World Overlays')".</summary>
	internal string DescribeMarkers( int slot )
	{
		if ( !MarkerWords || slot < 0 ) return "";
		var reached = Volatile.Read( ref markerWords[slot * 2] );
		var done = Volatile.Read( ref markerWords[slot * 2 + 1] );
		var count = Volatile.Read( ref markerTrails[slot].Count );
		if ( done == count && reached == count ) return $" [markers {count}/{count}]";
		string Name( uint n ) => n >= 1 && n <= count ? $"'{MarkerName( slot, n )}'" : "none";
		return $" [markers reached {reached}/{count}, done {done}/{count}: done to {Name( done )}, first not done {Name( done + 1 )}, reached {Name( reached )}, next {Name( reached + 1 )}]";
	}
}
