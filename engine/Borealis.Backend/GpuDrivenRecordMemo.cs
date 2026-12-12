using Borealis.Source2.Shaders;

namespace Borealis.Backend;

/// <summary>Each view caches a record memo per shader mode and set of cull options.</summary>
internal sealed class GpuDrivenRecordMemos
{
	readonly List<(uint Mode, bool NoColor, bool Ids, bool Lists, GpuDrivenRecordMemo Memo)> calls = new();

	public GpuDrivenRecordMemo For( uint mode, bool noColor, bool ids, bool lists )
	{
		lock ( calls )
		{
			foreach ( var call in calls )
			{
				if ( call.Mode == mode && call.NoColor == noColor && call.Ids == ids && call.Lists == lists ) return call.Memo;
			}

			var made = new GpuDrivenRecordMemo();
			calls.Add( (mode, noColor, ids, lists, made) );
			return made;
		}
	}
}

/// <summary>
/// Each slot caches one batch's record lookups across calls with matching keys and epochs. Ringing stages and workers
/// that cannot take the memo lock fetch records from the tables.
/// </summary>
internal sealed class GpuDrivenRecordMemo
{
	public struct Slot
	{
		public GpuMaterial Material;
		public int Version;

		/// <summary>The bucket's variant, or its surface pass: the stages whose material records these are.</summary>
		public object Stages;
		public bool DepthOnly;

		/// <summary>Whether the bucket has a pixel record: not depth-only, or drawing ids with its own pixel shader.</summary>
		public bool PixelRecord;

		/// <summary>The bucket's attribute hashes for its vertex and pixel stage (<see cref="BackendContext"/>'s AttributeHash).</summary>
		public int VertexAttributes, PixelAttributes;
		public object Owner;

		/// <summary>The owner's <see cref="AggregateObject.Releases"/>: one released since gets its records again.</summary>
		public int OwnerReleases;
		public int Fragments;
		public PooledGeometry Pooled;
		public VertexLayout Layout;
		public ShaderVariant CpuDriven;
		public bool Positions, Visibility;
		public uint Flags;

		public uint Vertex, Pixel, FragmentRecords, VisibilityFirst, VertexBase;
		public int VisibilityEpoch, RecordEpoch;
	}

	Slot[] slots = [];

	public ref Slot At( int index )
	{
		if ( index >= slots.Length ) Array.Resize( ref slots, Math.Max( index + 1, slots.Length * 2 ) );
		return ref slots[index];
	}
}
