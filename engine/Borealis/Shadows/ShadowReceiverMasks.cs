using System.Runtime.InteropServices;

namespace Borealis.Shadows;

/// <summary>
/// The CPU marks shadow-map cells for receivers missing from the depth prepass.
/// The compute shader ORs in cells reached by depth samples for subsequent GPU culls.
/// </summary>
internal sealed class ShadowReceiverMasks : IDisposable
{
	/// <summary>Cells along each side of a mask (<c>ReceiverMaskCells</c>).</summary>
	public const int Cells = 64;

	/// <summary>Most masks a frame makes (<c>ReceiverMaxMasks</c>).</summary>
	public const int MaxMasks = 8;

	const int RowWords = Cells / 32;
	const int Words = Cells * RowWords;

	/// <summary>Bytes of one mask: its header, then its bits.</summary>
	public static readonly int MaskBytes = ReceiverMaskHeaderSize + Words * 4;

	static int ReceiverMaskHeaderSize => Marshal.SizeOf<MaskHeader>();

	/// <summary>Diagnostics: the masks are made, but cull nothing.</summary>
	internal static bool Culls { get; set; } = true;

	internal static bool Enabled { get; set; } = !Array.Exists( Environment.GetCommandLineArgs(), a => a.Equals( "-no-receiver-masks", StringComparison.OrdinalIgnoreCase ) );

	[StructLayout( LayoutKind.Sequential, Pack = 4 )]
	struct MaskHeader
	{
		public System.Numerics.Vector4 RowX, RowY, Sphere0, Sphere1;
		public float Margin;
		public uint Culls, Reserved0, Reserved1;
	}

	readonly byte[] staging = new byte[MaxMasks * MaskBytes];
	GpuBuffer buffer;

	/// <summary>
	/// Pause masks after sustained low triangle savings. Retry in bursts long enough to read delayed GPU counts,
	/// doubling the interval between unsuccessful trials up to <see cref="MaxTestInterval"/>.
	/// </summary>
	bool pays = true;
	int frame, nextTest, testInterval = FirstTestInterval, failStreak, testLeft;

	const long PayTriangles = 250_000;
	const int FailFrames = 30, TestFrames = 8, FirstTestInterval = 30, MaxTestInterval = 240;

	static readonly bool LogDecisions = Environment.GetEnvironmentVariable( "BOREALIS_RECEIVER_LOG" ) == "1";

	/// <summary>Diagnostics: make masks every frame, whether they pay or not.</summary>
	internal static bool Always { get; set; } = Array.Exists( Environment.GetCommandLineArgs(), a => a.Equals( "-receiver-masks-always", StringComparison.OrdinalIgnoreCase ) );

	/// <summary>Whether this frame makes masks (<see cref="Begin"/> decided).</summary>
	public bool Wanted { get; private set; }

	/// <summary>
	/// Whether an effect read the sun's shadows off surfaces in the frame before this one, or in the
	/// <see cref="EffectHoldFrames"/> frames before that: a dispatch or full-screen draw of a material that declares it
	/// (<see cref="GpuMaterial.ReadsSunShadowsOffSurfaces"/>), counted by the device (<see cref="GpuDevice.OffSurfaceSunReads"/>).
	/// Effects record after the masks, so it goes by the frames before: an effect's first frame can miss casters its rays meet
	/// away from every receiver.
	/// </summary>
	public bool EffectsReadSunShadows => frame - effectReadFrame < EffectHoldFrames;

	/// <summary>Frames the masks go on keeping every caster after an effect's last, for effects that skip frames.</summary>
	public const int EffectHoldFrames = 4;

	long effectReads = -1;
	int effectReadFrame = int.MinValue / 2;

	/// <summary>Start a frame: no masks yet; whether to make them, from what they left out a few frames ago.</summary>
	public void Begin( GpuDevice device )
	{
		Count = 0;
		frame++;
		// Its first frame takes the count as it finds it: reads before then came before this render system drew
		var reads = device?.OffSurfaceSunReads ?? 0;
		if ( reads != effectReads && effectReads >= 0 ) effectReadFrame = frame;
		effectReads = reads;

		var culled = device?.ReceiverMaskCulledTriangles ?? -1;
		if ( culled < 0 )
		{
			Wanted = true;
			return;
		}

		if ( pays )
		{
			failStreak = culled >= PayTriangles ? 0 : failStreak + 1;
			if ( failStreak >= FailFrames )
			{
				pays = false;
				failStreak = 0;
				nextTest = frame + testInterval;
				if ( LogDecisions ) Console.WriteLine( $"receiver masks: frame {frame} off ({culled} triangles left out)" );
			}
		}
		else if ( testLeft > 0 && --testLeft == 0 )
		{
			// GPU counts from the start of the trial are available on its last frame.
			if ( culled >= PayTriangles )
			{
				pays = true;
				testInterval = FirstTestInterval;
			}
			else
			{
				testInterval = Math.Min( testInterval * 2, MaxTestInterval );
				nextTest = frame + testInterval;
			}

			if ( LogDecisions ) Console.WriteLine( $"receiver masks: frame {frame} test {(pays ? "pays" : "fails")} ({culled} triangles left out)" );
		}
		else if ( testLeft == 0 && frame >= nextTest )
			testLeft = TestFrames;

		Wanted = pays || testLeft > 0 || Always;
	}

	/// <summary>The masks this frame made.</summary>
	public int Count { get; private set; }

	/// <summary>The buffer holding the masks, made the first time a frame makes one.</summary>
	public GpuBuffer Buffer => buffer;

	/// <summary>
	/// A mask for a sun shadow view whose map <paramref name="worldToProjection"/> draws, read where <paramref name="receivers"/>
	/// says: its byte offset in <see cref="Buffer"/>, or -1 when the frame has no room for another.
	/// </summary>
	public int Add( in Matrix worldToProjection, in ShadowReceivers receivers )
	{
		if ( Count >= MaxMasks || !Wanted ) return -1;
		buffer ??= new GpuBuffer( MaxMasks * MaskBytes / 4, 4, GpuBuffer.UsageFlags.ByteAddress, "Borealis receiver masks" );

		var at = Count++ * MaskBytes;
		var rowX = Row( worldToProjection, 0 );
		var rowY = Row( worldToProjection, 1 );
		var scale = MathF.Max( new Vector3( rowX.X, rowX.Y, rowX.Z ).Length, new Vector3( rowY.X, rowY.Y, rowY.Z ).Length );
		ref var header = ref MemoryMarshal.AsRef<MaskHeader>( staging.AsSpan( at, ReceiverMaskHeaderSize ) );
		header = new MaskHeader
		{
			RowX = rowX,
			RowY = rowY,
			Sphere0 = new System.Numerics.Vector4( receivers.Sphere0.x, receivers.Sphere0.y, receivers.Sphere0.z, receivers.Cylinders ? -1 : receivers.Radius0 ),
			Sphere1 = new System.Numerics.Vector4( receivers.Sphere1.x, receivers.Sphere1.y, receivers.Sphere1.z, receivers.Cylinders ? -1 : receivers.Radius1 ),
			Margin = receivers.Margin * scale,
			Culls = 1,
		};
		staging.AsSpan( at + ReceiverMaskHeaderSize, Words * 4 ).Clear();
		return at;
	}

	/// <summary>A row of the transform: what it makes of each axis and of the origin, in clip component <paramref name="row"/>.</summary>
	static System.Numerics.Vector4 Row( in Matrix m, int row )
	{
		var n = m._numerics;
		static float At( System.Numerics.Vector4 v, int i ) => i == 0 ? v.X : i == 1 ? v.Y : i == 2 ? v.Z : v.W;
		return new System.Numerics.Vector4(
			At( System.Numerics.Vector4.Transform( new System.Numerics.Vector4( 1, 0, 0, 0 ), n ), row ),
			At( System.Numerics.Vector4.Transform( new System.Numerics.Vector4( 0, 1, 0, 0 ), n ), row ),
			At( System.Numerics.Vector4.Transform( new System.Numerics.Vector4( 0, 0, 1, 0 ), n ), row ),
			At( System.Numerics.Vector4.Transform( new System.Numerics.Vector4( 0, 0, 0, 1 ), n ), row ) );
	}

	/// <summary>Mark every mask where a box's points may read it: a receiver the depth doesn't hold.</summary>
	public void MarkBox( Vector3 center, Vector3 extents )
	{
		for ( int k = 0; k < Count; k++ )
		{
			var at = k * MaskBytes;
			ref readonly var header = ref MemoryMarshal.AsRef<MaskHeader>( staging.AsSpan( at, ReceiverMaskHeaderSize ) );
			if ( header.Culls == 0 ) continue;
			var x = Clip( header.RowX, center, extents, header.Margin );
			var y = Clip( header.RowY, center, extents, header.Margin );
			if ( !float.IsFinite( x.Lo ) || !float.IsFinite( x.Hi ) || !float.IsFinite( y.Lo ) || !float.IsFinite( y.Hi ) )
			{
				Disable( k );
				continue;
			}

			if ( x.Hi < -1 || y.Hi < -1 || x.Lo > 1 || y.Lo > 1 ) continue;
			int x0 = Cell( x.Lo ), x1 = Cell( x.Hi ), y0 = Cell( y.Lo ), y1 = Cell( y.Hi );
			var bits = MemoryMarshal.Cast<byte, uint>( staging.AsSpan( at + ReceiverMaskHeaderSize, Words * 4 ) );
			for ( int cy = y0; cy <= y1; cy++ )
				for ( int cx = x0; cx <= x1; cx++ )
					bits[cy * RowWords + cx / 32] |= 1u << (cx & 31);
		}
	}

	static (float Lo, float Hi) Clip( System.Numerics.Vector4 row, Vector3 center, Vector3 extents, float margin )
	{
		var c = row.X * center.x + row.Y * center.y + row.Z * center.z + row.W;
		var r = MathF.Abs( row.X ) * extents.x + MathF.Abs( row.Y ) * extents.y + MathF.Abs( row.Z ) * extents.z + margin;
		return (c - r, c + r);
	}

	static int Cell( float clip ) => Math.Clamp( (int)(Math.Clamp( clip * 0.5f + 0.5f, 0, 1 ) * Cells), 0, Cells - 1 );

	/// <summary>Make every mask keep every caster: something reads the maps where neither the depth nor a box says.</summary>
	public void DisableAll()
	{
		for ( int k = 0; k < Count; k++ ) Disable( k );
	}

	void Disable( int k ) => MemoryMarshal.AsRef<MaskHeader>( staging.AsSpan( k * MaskBytes, ReceiverMaskHeaderSize ) ).Culls = 0;

	/// <summary>Whether any mask still culls.</summary>
	public bool AnyCulls
	{
		get
		{
			for ( int k = 0; k < Count; k++ )
				if ( MemoryMarshal.AsRef<MaskHeader>( staging.AsSpan( k * MaskBytes, ReceiverMaskHeaderSize ) ).Culls != 0 ) return true;
			return false;
		}
	}

	/// <summary>Upload the frame's masks as the CPU made them, after the culls of the frame before have read theirs.</summary>
	public void Upload( GpuContext context )
	{
		if ( Count == 0 || buffer is null ) return;
		context.BufferBarrier( buffer, GpuStage.ComputeShader, GpuAccess.ShaderRead | GpuAccess.ShaderWrite, GpuStage.Transfer, GpuAccess.TransferWrite );
		context.UploadBuffer<byte>( buffer, staging.AsSpan( 0, Count * MaskBytes ), 0 );
		context.BufferBarrier( buffer, GpuStage.Transfer, GpuAccess.TransferWrite, GpuStage.ComputeShader, GpuAccess.ShaderRead | GpuAccess.ShaderWrite );
	}

	public void Dispose()
	{
		buffer?.Dispose();
		buffer = null;
	}
}
