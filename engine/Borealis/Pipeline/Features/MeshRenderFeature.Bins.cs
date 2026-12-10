using System.Runtime.CompilerServices;

namespace Borealis.Features;

/// <summary>
/// Persistent bins group compatible instances and cache their draw sort keys.
/// </summary>
internal sealed partial class MeshRenderFeature
{
	/// <summary>
	/// Draw state shared by one instanced run. Each custom object has its own bin.
	/// </summary>
	internal sealed class Bin
	{
		public readonly RenderMesh Mesh;
		public readonly int Lod;
		public readonly GpuMaterial Override;
		public readonly bool OverrideBlends;
		public readonly DrawFilter Filter;
		public readonly ShaderParameters Attributes;
		public readonly ShaderParameters Lightmap;
		public readonly ShaderParameters Probe;
		public readonly bool ReadsFrameBuffer;
		public readonly bool Skinned;
		public readonly bool Deformed;
		public readonly bool Morphable;
		public readonly bool Tinted;
		public readonly DrawCallbacks Callbacks;
		public readonly CustomObject Custom;

		/// <summary>
		/// Its objects cast shadows from both faces (<see cref="MeshObject.ShadowTwoSided"/>): shadow views draw them two-sided.
		/// </summary>
		public readonly bool ShadowTwoSided;

		/// <summary>
		/// Its objects' transforms mirror them (<see cref="MeshObject.Mirrored"/>): every pass draws them with the opposite front face.
		/// </summary>
		public readonly bool Mirrored;

		/// <summary>
		/// Its batched lists' sort key (<see cref="OpaqueKey"/>), or a custom object's.
		/// </summary>
		public readonly ulong Key;

		/// <summary>
		/// The draws of its LOD its filter keeps, in order, and each one's sort key above the 24 index bits (<see cref="ItemKey"/>).
		/// </summary>
		public readonly int[] Draws;
		public readonly ulong[] DrawKeys;

		/// <summary>
		/// Callbacks bracket an individual object's draws, so those objects need separate runs.
		/// </summary>
		public readonly bool Joins;

		/// <summary>
		/// Mixed-blend meshes use filtered bins for lists that draw only part of the mesh.
		/// </summary>
		public readonly bool Partial;

		/// <summary>
		/// The grouping a view last counted it in (<see cref="GroupByBin"/>), its visible objects there, and where the next goes.
		/// </summary>
		internal int Stamp;
		internal int Count;
		internal int Fill;

		/// <summary>
		/// Last main-view prepare that used this bin, and whether cached references must reacquire it.
		/// </summary>
		internal int Used;
		internal bool Dropped;

		Bin opaque, translucent;

		internal Bin( in BinKey key, ulong batchKey )
		{
			Mesh = key.Mesh;
			Lod = key.Lod;
			Override = key.Override;
			OverrideBlends = key.OverrideBlends;
			Filter = key.Filter;
			Attributes = key.Attributes;
			Lightmap = key.Lightmap;
			Probe = key.Probe;
			ReadsFrameBuffer = key.ReadsFrameBuffer;
			Skinned = key.Skinned;
			Deformed = key.Deformed;
			Morphable = key.Morphable;
			Tinted = !Skinned && Mesh.HasDrawTints;
			Callbacks = key.Callbacks;
			ShadowTwoSided = key.ShadowTwoSided;
			Mirrored = key.Mirrored;
			Key = batchKey;
			Joins = Callbacks is null;
			Partial = Override is null && Mesh.BlendForLod( Lod ) == MeshBlend.Partial;

			// A partially blended object draws only the list's part of its draws (ListDefinition.Draws)
			var draws = Mesh.DrawsForLod( Lod );
			var kept = 0;
			Span<int> scratch = draws.Length <= 64 ? stackalloc int[draws.Length] : new int[draws.Length];
			for ( int d = 0; d < draws.Length; d++ )
			{
				if ( Filter == DrawFilter.Opaque && draws[d].Translucent ) continue;
				if ( Filter == DrawFilter.Translucent && !draws[d].Translucent ) continue;
				scratch[kept++] = d;
			}

			Draws = scratch[..kept].ToArray();
			DrawKeys = new ulong[kept];
			var state = StateBits( Attributes, Lightmap, Probe );
			var hashed = (Material: (GpuMaterial)null, Bits: 0u);
			for ( int i = 0; i < kept; i++ )
				DrawKeys[i] = ItemKey( this, Draws[i], state, ref hashed );
		}

		internal Bin( CustomObject custom )
		{
			Custom = custom;
			Key = (ulong)(uint)RuntimeHelpers.GetHashCode( custom ) << 8;
			Draws = [];
			DrawKeys = [];
		}

		/// <summary>
		/// The bin the lists drawing only <paramref name="filter"/>'s draws put its objects in.
		/// </summary>
		[MethodImpl( MethodImplOptions.AggressiveInlining )]
		public Bin ForFilter( DrawFilter filter, MeshRenderFeature feature )
		{
			if ( !Partial || filter == DrawFilter.All ) return this;

			ref var bin = ref filter == DrawFilter.Opaque ? ref opaque : ref translucent;
			if ( bin is null || bin.Dropped ) bin = feature.BinFor( new BinKey( Mesh, Lod, Override, OverrideBlends, filter, Attributes, Lightmap, Probe, ReadsFrameBuffer, Deformed, Morphable, Callbacks, ShadowTwoSided, Skinned, Mirrored ) );
			return bin;
		}
	}

	/// <summary>
	/// What a <see cref="Bin"/> is found by: the state objects must share to instance together, compared by reference.
	/// </summary>
	internal readonly record struct BinKey( RenderMesh Mesh, int Lod, GpuMaterial Override, bool OverrideBlends, DrawFilter Filter, ShaderParameters Attributes,
		ShaderParameters Lightmap, ShaderParameters Probe, bool ReadsFrameBuffer, bool Deformed, bool Morphable, DrawCallbacks Callbacks, bool ShadowTwoSided, bool Skinned, bool Mirrored )
	{
		public bool Equals( BinKey other ) => ReferenceEquals( Mesh, other.Mesh ) && Lod == other.Lod && ReferenceEquals( Override, other.Override ) && OverrideBlends == other.OverrideBlends
			&& Filter == other.Filter && ReferenceEquals( Attributes, other.Attributes ) && ReferenceEquals( Lightmap, other.Lightmap ) && ReferenceEquals( Probe, other.Probe )
			&& ReadsFrameBuffer == other.ReadsFrameBuffer && Deformed == other.Deformed && Morphable == other.Morphable && ReferenceEquals( Callbacks, other.Callbacks ) && ShadowTwoSided == other.ShadowTwoSided
			&& Skinned == other.Skinned && Mirrored == other.Mirrored;

		public override int GetHashCode() => HashCode.Combine( RuntimeHelpers.GetHashCode( Mesh ), Lod, RuntimeHelpers.GetHashCode( Override ), RuntimeHelpers.GetHashCode( Attributes ),
			RuntimeHelpers.GetHashCode( Lightmap ), RuntimeHelpers.GetHashCode( Probe ), RuntimeHelpers.GetHashCode( Callbacks ),
			(int)Filter | (OverrideBlends ? 4 : 0) | (ReadsFrameBuffer ? 8 : 0) | (Deformed ? 16 : 0) | (Morphable ? 32 : 0) | (ShadowTwoSided ? 64 : 0) | (Skinned ? 128 : 0) | (Mirrored ? 256 : 0) );
	}

	/// <summary>
	/// Every bin something drew with lately, by its state. Main thread only.
	/// </summary>
	readonly Dictionary<BinKey, Bin> bins = new();

	/// <summary>
	/// The bin a mesh at a LOD and probe draws in, made when no bin has that state. Main thread only.
	/// </summary>
	Bin BinFor( MeshObject obj, int lod, ShaderParameters probe )
	{
		var skinned = obj.IsSkinned;
		var material = obj.MaterialOverride;
		return BinFor( new BinKey( obj.Mesh, lod, material, material is not null && (obj.OverrideTranslucent || obj.OverrideAlphaTest), DrawFilter.All, obj.Attributes,
			obj.LightmapAttributes, probe, obj.WantsFrameBufferCopy, skinned && obj.IsDeformed, obj.MorphSource is not null, obj.Callbacks, obj.ShadowTwoSided, skinned, obj.Mirrored ) );
	}

	Bin BinFor( in BinKey key )
	{
		if ( bins.TryGetValue( key, out var bin ) ) return bin;

		bin = new Bin( key, OpaqueKey( key.Mesh, key.Lod, key.Override, key.Attributes, key.Lightmap, key.Probe ) ) { Used = mainPrepares };
		bins.Add( key, bin );
		keysMade++;
		return bin;
	}

	/// <summary>
	/// Main-view preparation counter used to age bins.
	/// </summary>
	int mainPrepares;

	/// <summary>
	/// Lifetime in main-view prepares and interval between eviction checks. A long lifetime avoids churn as objects
	/// switch LODs.
	/// </summary>
	internal const int BinLifetime = 1024;
	internal const int BinSweepInterval = 64;

	/// <summary>
	/// Age-based sweeps run only when the total bin count exceeds this threshold.
	/// </summary>
	internal const int KeptBins = 4096;

	/// <summary>
	/// Evict old bins above the retention limit. Cached entries reacquire evicted bins on use.
	/// </summary>
	void DropUnusedBins()
	{
		if ( ++mainPrepares % BinSweepInterval != 0 || bins.Count <= KeptBins ) return;

		foreach ( var (key, bin) in bins )
		{
			if ( mainPrepares - bin.Used < BinLifetime ) continue;
			bin.Dropped = true;
			bins.Remove( key );
		}
	}

	internal int BinCount => bins.Count;

	int groupStamp;
	Bin[] touched = new Bin[64];
	ulong[] touchedKeys = new ulong[64];
	int[] grouped = new int[256];

	/// <summary>
	/// Sort the occupied bins by batch key and distribute objects in visible order within each bin.
	/// </summary>
	void GroupByBin( Bucket bucket, DrawFilter filter )
	{
		var count = bucket.Count;
		var items = bucket.Items.AsSpan( 0, count );
		var stamp = ++groupStamp;
		var touchedCount = 0;

		foreach ( var k in items )
		{
			var bin = classified[k].Bin.ForFilter( filter, this );
			if ( bin.Stamp != stamp )
			{
				bin.Stamp = stamp;
				bin.Count = 0;
				if ( touchedCount == touched.Length )
				{
					Array.Resize( ref touched, touchedCount * 2 );
					Array.Resize( ref touchedKeys, touchedCount * 2 );
				}

				touched[touchedCount] = bin;
				touchedKeys[touchedCount++] = bin.Key;
			}

			bin.Count++;
		}

		if ( touchedCount == 1 ) return;

		var keys = touchedKeys.AsSpan( 0, touchedCount );
		var order = touched.AsSpan( 0, touchedCount );
		if ( !IsSorted( keys ) )
		{
			keys.Sort( order );
			BucketsSorted++;
		}

		var start = 0;
		foreach ( var bin in order )
		{
			bin.Fill = start;
			start += bin.Count;
		}

		if ( grouped.Length < count ) grouped = new int[Math.Max( count, grouped.Length * 2 )];
		foreach ( var k in items )
			grouped[classified[k].Bin.ForFilter( filter, this ).Fill++] = k;

		grouped.AsSpan( 0, count ).CopyTo( items );
	}
}
