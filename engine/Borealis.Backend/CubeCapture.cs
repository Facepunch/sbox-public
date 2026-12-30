using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using System.Runtime.InteropServices;

namespace Borealis.Backend;

/// <summary>
/// <c>Render</c> copies each of the six cube faces as it finishes so later faces can sample it.
/// For incremental captures, <see cref="RenderFace"/> leaves the cube untouched until <see cref="FinishFaces(GpuTexture, int?)"/> copies all six faces.
/// </summary>
/// <remarks>
/// Each GGX pass samples a snapshot of the cube to avoid a read/write hazard. Faces require a <see cref="BackendRenderHost"/> on the same device.
/// </remarks>
public sealed class CubeCapture : IDisposable
{
	/// <summary>The number of output mip levels required by the environment map filter.</summary>
	public const int Mips = 7;

	// Slice order matches SceneCamera.CubeRotations.
	static readonly Rotation[] FaceRotations =
	{
		Rotation.LookAt( Vector3.Backward, Vector3.Right ),
		Rotation.LookAt( Vector3.Forward, Vector3.Right ),
		Rotation.LookAt( Vector3.Right, Vector3.Up ),
		Rotation.LookAt( Vector3.Left, Vector3.Down ),
		Rotation.LookAt( Vector3.Down, Vector3.Right ),
		Rotation.LookAt( Vector3.Up, Vector3.Right ),
	};

	readonly BackendDevice device;
	readonly Device gpu;
	readonly int size, samples;
	readonly RenderSystem[] faces = new RenderSystem[6];
	readonly ViewTarget[] targets = new ViewTarget[6];
	readonly BufferHandle staging, red;
	readonly BackendTexture filterSource;

	// Compact destinations share an RGBA16F work cube for rendering and filtering.
	BackendTexture work;
	byte[] reprojectionBuffer;
	readonly ShaderFile filter;
	readonly ShaderDrawer drawer;
	readonly ShaderAttributes attributes = new();
	readonly RenderView view = new() { Name = "Cube capture", FieldOfView = 90, Capture = true };

	/// <summary>
	/// Captures into cubes of <paramref name="size"/> (a power of two), the size <c>EnvmapProbe.Resolution</c> gives, drawing
	/// the faces with <paramref name="samples"/> (resolved before they're copied in): a view's count, so the faces' draws make
	/// the pipelines the view's do rather than single-sampled ones of their own.
	/// </summary>
	public CubeCapture( BackendDevice device, int size, int samples = 1 )
	{
		this.device = device;
		gpu = device.Gpu;
		this.size = size;
		this.samples = Math.Max( samples, 1 );
		staging = gpu.CreateBuffer( new BufferInfo { Size = 6L * size * size * 8, Usage = BufferUsage.CopySource, Name = "Cube capture faces" } );
		red = gpu.CreateBuffer( new BufferInfo { Size = (long)size * size * 8, Usage = BufferUsage.CopySource, Name = "Cube capture red" } );
		gpu.WriteBuffer( red, RedFace( size ) );
		filterSource = (BackendTexture)CreateCube( device, size, "Cube capture filter source" );
		filter = device.Shaders.Load( BackendDevice.CubeFilterShader );
		drawer = new ShaderDrawer( device ) { MaterialObjects = false };
		view.Viewport = new Rect( 0, 0, size, size );
	}

	/// <summary>Whether the filter shader is built; without it captures have no rough mips.</summary>
	public bool CanFilter => filter is not null;

	/// <summary>The cubes this capture makes, in pixels.</summary>
	public int Size => size;

	/// <summary>The samples its faces draw with.</summary>
	public int Samples => samples;

	/// <summary>
	/// A cube to capture into, as <c>EnvmapProbe</c> makes one: RGBA16F, <see cref="Mips"/> mips, writable by compute,
	/// cleared to black and left readable.
	/// </summary>
	public static GpuTexture CreateCube( BackendDevice device, int size, string name )
	{
		var cube = (BackendTexture)device.CreateTexture( new TextureDesc
		{
			Width = size,
			Height = size,
			Depth = 1,
			Format = TextureFormat.RGBA16161616F,
			Samples = 1,
			Mips = Mips,
			Cube = true,
			RenderTarget = true,
			Storage = true,
		}, name );

		device.Clear( cube, Color.Transparent );
		return cube;
	}

	/// <summary>
	/// Selects RG11B10 float when the device supports rendering and blitting to it, otherwise RGBA16F.
	/// Probe captures render and filter in RGBA16F before copying into compact storage.
	/// </summary>
	public static TextureFormat CompactFormat( BackendDevice device ) => device.Gpu.Supports( Format.RG11B10Float, TextureUsage.Sampled | TextureUsage.ColorTarget ) && device.Gpu.SupportsBlitInto( Format.RG11B10Float ) && device.Gpu.SupportsBlitFrom( Format.RG11B10Float )
		? TextureFormat.R11G11B10F : TextureFormat.RGBA16161616F;

	/// <summary>
	/// Renders and filters a cube at <paramref name="position"/> with the given rotation and clip planes.
	/// Call once per frame after <see cref="BackendDevice.BeginFrame"/>. The optional setup supplies lighting, fog and time.
	/// </summary>
	public void Render( RenderWorld world, Vector3 position, Rotation rotation, float zNear, float zFar, GpuTexture cube, RenderView setup = null )
	{
		view.Position = position;
		view.ZNear = zNear;
		view.ZFar = zFar;
		view.AmbientLight = setup?.AmbientLight;
		view.Fog = setup?.Fog;
		view.GradientFog = setup?.GradientFog;
		view.Time = setup?.Time;
		Render( cube, ( i, target ) =>
		{
			view.Rotation = rotation * FaceRotations[i];
			(faces[i] ??= new RenderSystem { ParallelRecording = false, DrawsNormalsTarget = samples > 1 }).Render( world, view, target );
		}, 0 );
	}

	/// <summary>Six per-face capture transforms stored inline without heap allocation.</summary>
	public struct FaceTransforms
	{
		/// <summary>Capture transform for face 0.</summary>
		public Transform F0;

		/// <summary>Capture transform for face 1.</summary>
		public Transform F1;

		/// <summary>Capture transform for face 2.</summary>
		public Transform F2;

		/// <summary>Capture transform for face 3.</summary>
		public Transform F3;

		/// <summary>Capture transform for face 4.</summary>
		public Transform F4;

		/// <summary>Capture transform for face 5.</summary>
		public Transform F5;

		/// <summary>Gets or sets the capture transform for face <paramref name="index"/> (<c>0..5</c>).</summary>
		public Transform this[int index]
		{
			readonly get => index switch
			{
				0 => F0,
				1 => F1,
				2 => F2,
				3 => F3,
				4 => F4,
				5 => F5,
				_ => throw new ArgumentOutOfRangeException( nameof( index ) )
			};
			set
			{
				switch ( index )
				{
					case 0: F0 = value; break;
					case 1: F1 = value; break;
					case 2: F2 = value; break;
					case 3: F3 = value; break;
					case 4: F4 = value; break;
					case 5: F5 = value; break;
					default: throw new ArgumentOutOfRangeException( nameof( index ) );
				}
			}
		}

		/// <summary>Creates a <see cref="FaceTransforms"/> with every face set to <paramref name="transform"/>.</summary>
		public static FaceTransforms Uniform( in Transform transform ) => new()
		{
			F0 = transform,
			F1 = transform,
			F2 = transform,
			F3 = transform,
			F4 = transform,
			F5 = transform,
		};
	}

	/// <summary>
	/// Pose and static proxy geometry for reprojecting un-updated cubemap faces (<c>D_PASS == 2</c>) from their previous captures.
	/// </summary>
	public struct ReprojectionSetup
	{
		/// <summary>Current probe transform in mirrored cube space (<c>WorldTransform.WithScale( -1 )</c>).</summary>
		public Transform CurrentCubeTransform;

		/// <summary>Previous capture transforms in mirrored cube space for faces <c>0..5</c> (<c>WorldTransform.WithScale( -1 )</c>).</summary>
		public FaceTransforms PrevFaceTransforms;

		/// <summary>Parallax proxy mode (<c>0</c> = Box, <c>1</c> = Sphere, <c>2</c> = NoParallax).</summary>
		public int ProjectionMode;

		/// <summary>Parallax proxy bounds in mirrored cube space (<c>new BBox( -probeBounds.Maxs, -probeBounds.Mins )</c>).</summary>
		public BBox Bounds;
	}

	[StructLayout( LayoutKind.Sequential, Pack = 4 )]
	struct ReprojectionConstants
	{
		public Matrix CurCubeToWorld;
		public Matrix PrevWorldToCube0;
		public Matrix PrevWorldToCube1;
		public Matrix PrevWorldToCube2;
		public Matrix PrevWorldToCube3;
		public Matrix PrevWorldToCube4;
		public Matrix PrevWorldToCube5;
		public Vector3 BoxMins;
		public uint Size;
		public Vector3 BoxMaxs;
		public uint StaleFaceMask;
		public uint ProjectionMode;
		public uint Pad0;
		public uint Pad1;
		public uint Pad2;
	}

	/// <summary>
	/// The caller renders and submits each face in <c>SceneCamera.CubeRotations</c> order. <paramref name="afterFace"/> runs after the copy to the cube, with that face's target.
	/// Use filter quality 0 for fast, 1 for quality, or null to skip filtering.
	/// </summary>
	public void Render( GpuTexture cube, Action<int, ViewTarget> renderFace, int? filterQuality, Action<int, ViewTarget> afterFace = null )
		=> Render( cube, renderFace, filterQuality, 0x3Fu, null, afterFace );

	/// <summary>
	/// Renders only the faces selected by <paramref name="faceMask"/> (bits <c>0..5</c>) in <c>SceneCamera.CubeRotations</c> order,
	/// optionally reprojecting unrendered faces using <paramref name="reprojection"/>, and runs <paramref name="filterQuality"/> if set.
	/// </summary>
	public void Render( GpuTexture cube, Action<int, ViewTarget> renderFace, int? filterQuality, uint faceMask, ReprojectionSetup? reprojection = null, Action<int, ViewTarget> afterFace = null )
		=> Render( cube, renderFace, filterQuality, faceMask, reprojection, afterFace, out _ );

	/// <summary>
	/// Renders only the faces selected by <paramref name="faceMask"/> (bits <c>0..5</c>) in <c>SceneCamera.CubeRotations</c> order,
	/// optionally reprojecting unrendered faces using <paramref name="reprojection"/>, runs <paramref name="filterQuality"/> if set,
	/// and reports whether stale-face reprojection actually dispatched via <paramref name="reprojected"/>.
	/// </summary>
	public void Render( GpuTexture cube, Action<int, ViewTarget> renderFace, int? filterQuality, uint faceMask, ReprojectionSetup? reprojection, Action<int, ViewTarget> afterFace, out bool reprojected )
	{
		var destination = Destination( cube );
		faceMask &= 0x3Fu;
		var staleMask = (~faceMask) & 0x3Fu;
		var hasReprojection = reprojection is not null && staleMask != 0 && filter is not null;

		using var zone = Zones.CubeCapture.Start();
		var into = Into( destination );
		if ( into != destination && faceMask != 0x3Fu )
		{
			CopyIn( destination, into, 0, 1 );
		}
		else if ( afterFace is not null && faceMask == 0x3Fu )
		{
			ClearMip0( into );
			if ( into != destination ) CopyOut( into, destination, 0, 1 );
		}

		if ( hasReprojection ) SnapshotMip0( into );

		for ( int i = 0; i < 6; i++ )
		{
			if ( (faceMask & (1u << i)) == 0 ) continue;
			var target = Target( i );
			renderFace( i, target );
			CopyFace( i, target, into );

			// Later faces and callbacks must see the completed slice.
			if ( into != destination ) CopyOut( into, destination, 0, 1, i );
			afterFace?.Invoke( i, target );
		}

		reprojected = hasReprojection && ReprojectStaleFaces( into, staleMask, reprojection.Value );

		if ( filterQuality is { } quality )
		{
			Filter( into, quality );
			if ( into != destination ) CopyOut( into, destination, reprojected ? 0 : 1, reprojected ? Mips : Mips - 1 );
		}
		else if ( into != destination && reprojected )
		{
			CopyOut( into, destination, 0, 1 );
		}
	}

	BackendTexture Destination( GpuTexture cube )
	{
		var destination = (BackendTexture)cube;
		if ( destination.Width != size ) throw new ArgumentException( $"The cube is {destination.Width} wide; this capture makes {size}", nameof( cube ) );
		return destination;
	}

	BackendTexture Into( BackendTexture destination ) => destination.Format == TextureFormat.RGBA16161616F ? destination : work ??= (BackendTexture)CreateCube( device, size, "Cube capture work" );

	/// <summary>Convert the work cube's selected mips and faces to the destination format, leaving both cubes readable.</summary>
	void CopyOut( BackendTexture from, BackendTexture cube, int firstMip, int mips, int face = -1 )
		=> BlitMips( from, cube, firstMip, mips, face, "Cube capture copy out" );

	/// <summary>Seed the work cube's selected mips and faces from the compact destination cube, leaving both cubes readable.</summary>
	void CopyIn( BackendTexture from, BackendTexture into, int firstMip, int mips, int face = -1 )
		=> BlitMips( from, into, firstMip, mips, face, "Cube capture copy in" );

	void BlitMips( BackendTexture from, BackendTexture to, int firstMip, int mips, int face, string label )
	{
		var list = gpu.BeginCommandList( QueueType.Graphics, label );
		list.Barrier( Mip( from.Handle, firstMip, mips, ImageLayout.ShaderRead, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead, face ) );
		list.Barrier( Mip( to.Handle, firstMip, mips, ImageLayout.ShaderRead, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, face ) );
		for ( int mip = firstMip; mip < firstMip + mips; mip++ )
		{
			var side = Math.Max( size >> mip, 1 );
			for ( int f = face < 0 ? 0 : face; f < (face < 0 ? 6 : face + 1); f++ )
				list.Blit( from.Handle, (0, 0, side, side), to.Handle, (0, 0, side, side), Borealis.Vulkan.Filter.Nearest, mip, mip, f, f );
		}

		list.Barrier( Mip( from.Handle, firstMip, mips, ImageLayout.CopySource, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.AllCommands, MemoryAccess.ShaderRead, face ) );
		list.Barrier( Mip( to.Handle, firstMip, mips, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead, face ) );
		gpu.Submit( list );
	}

	// A target of its own per face: a face's render system finds its target as its last frame left it
	ViewTarget Target( int i ) => targets[i] ??= ViewTarget.Create( new Vector2Int( size, size ), samples, TextureFormat.RGBA16161616F, TextureFormat.D32, $"Cube capture face {i}" );

	/// <summary>
	/// Render face <paramref name="i"/> into its target and leave it there, for a capture spread over frames: its faces go
	/// into the cube together (<see cref="FinishFaces(GpuTexture, int?)"/>), so the cube keeps its last capture until the new one is whole.
	/// Nothing else may capture at this size until it's finished.
	/// </summary>
	public void RenderFace( int i, Action<int, ViewTarget> renderFace )
	{
		using var zone = Zones.CubeCapture.Start();
		renderFace( i, Target( i ) );
	}

	/// <summary>Copy the six faces <see cref="RenderFace"/> rendered into <paramref name="cube"/>, then filter it as <see cref="Render(GpuTexture, Action{int, ViewTarget}, int?, Action{int, ViewTarget})"/> does.</summary>
	public void FinishFaces( GpuTexture cube, int? filterQuality )
		=> FinishFaces( cube, filterQuality, 0x3Fu, null );

	/// <summary>
	/// Copy the faces selected by <paramref name="faceMask"/> (bits <c>0..5</c>) that <see cref="RenderFace"/> rendered into
	/// <paramref name="cube"/>, optionally reproject unrendered faces from <paramref name="reprojection"/>, and filter it.
	/// </summary>
	public void FinishFaces( GpuTexture cube, int? filterQuality, uint faceMask, ReprojectionSetup? reprojection = null )
		=> FinishFaces( cube, filterQuality, faceMask, reprojection, out _ );

	/// <summary>
	/// Copy the faces selected by <paramref name="faceMask"/> (bits <c>0..5</c>) that <see cref="RenderFace"/> rendered into
	/// <paramref name="cube"/>, optionally reproject unrendered faces from <paramref name="reprojection"/>, filter it,
	/// and report whether stale-face reprojection actually dispatched via <paramref name="reprojected"/>.
	/// </summary>
	public void FinishFaces( GpuTexture cube, int? filterQuality, uint faceMask, ReprojectionSetup? reprojection, out bool reprojected )
	{
		var destination = Destination( cube );
		faceMask &= 0x3Fu;
		var staleMask = (~faceMask) & 0x3Fu;
		var hasReprojection = reprojection is not null && staleMask != 0 && filter is not null;

		using var zone = Zones.CubeCapture.Start();
		var into = Into( destination );
		if ( into != destination && faceMask != 0x3Fu ) CopyIn( destination, into, 0, 1 );
		if ( hasReprojection ) SnapshotMip0( into );

		for ( int i = 0; i < 6; i++ )
		{
			if ( (faceMask & (1u << i)) != 0 ) CopyFace( i, Target( i ), into );
		}

		reprojected = hasReprojection && ReprojectStaleFaces( into, staleMask, reprojection.Value );
		if ( filterQuality is { } quality ) Filter( into, quality );
		if ( into != destination )
		{
			if ( filterQuality is not null || faceMask == 0x3Fu || reprojected )
			{
				CopyOut( into, destination, 0, filterQuality is null ? 1 : Mips );
			}
			else
			{
				for ( int i = 0; i < 6; i++ )
				{
					if ( (faceMask & (1u << i)) != 0 ) CopyOut( into, destination, 0, 1, i );
				}
			}
		}
	}

	void SnapshotMip0( BackendTexture cube )
	{
		var list = gpu.BeginCommandList( QueueType.Graphics, "Cube capture snapshot mip 0" );
		list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.ShaderRead, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
		list.Barrier( Mip( filterSource.Handle, 0, 1, filterSource.Layout, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		list.CopyTexture( cube.Handle, filterSource.Handle, 0, 6 );
		list.Barrier( Mip( filterSource.Handle, 0, 1, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead ) );
		filterSource.Layout = ImageLayout.ShaderRead;
		list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.CopySource, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.AllCommands, MemoryAccess.ShaderRead ) );
		gpu.Submit( list );
	}

	static Matrix WorldToCubeMatrix( in Transform transform )
	{
		var scale = transform.Scale;
		var scaleSquared = scale.x * scale.x;
		if ( MathF.Abs( scaleSquared - 1.0f ) >= 1e-3f && scaleSquared != 0.0f ) scale /= scaleSquared;
		return Matrix.CreateTranslation( -transform.Position )
			* Matrix.CreateRotation( transform.Rotation ).Transpose()
			* Matrix.CreateScale( scale );
	}

	bool ReprojectStaleFaces( BackendTexture cube, uint staleFaceMask, in ReprojectionSetup reprojection )
	{
		if ( filter is null || staleFaceMask == 0 ) return false;

		var prevTransforms = reprojection.PrevFaceTransforms;
		var curWorldToCube = WorldToCubeMatrix( reprojection.CurrentCubeTransform );
		var constants = new ReprojectionConstants
		{
			CurCubeToWorld = curWorldToCube.Inverted,
			PrevWorldToCube0 = WorldToCubeMatrix( prevTransforms.F0 ),
			PrevWorldToCube1 = WorldToCubeMatrix( prevTransforms.F1 ),
			PrevWorldToCube2 = WorldToCubeMatrix( prevTransforms.F2 ),
			PrevWorldToCube3 = WorldToCubeMatrix( prevTransforms.F3 ),
			PrevWorldToCube4 = WorldToCubeMatrix( prevTransforms.F4 ),
			PrevWorldToCube5 = WorldToCubeMatrix( prevTransforms.F5 ),
			BoxMins = reprojection.Bounds.Mins,
			Size = (uint)size,
			BoxMaxs = reprojection.Bounds.Maxs,
			StaleFaceMask = staleFaceMask,
			ProjectionMode = (uint)reprojection.ProjectionMode,
		};

		reprojectionBuffer ??= new byte[Marshal.SizeOf<ReprojectionConstants>()];
		MemoryMarshal.Write( reprojectionBuffer, in constants );

		var mip0Array = gpu.CreateView( cube.Handle, new TextureViewInfo { Dimension = TextureDimension.Texture2DArray, BaseMip = 0, MipCount = 1, LayerCount = 6 } );
		var list = gpu.BeginCommandList( QueueType.Graphics, "Cube capture reproject" );
		list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.ShaderRead, ImageLayout.General, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite ) );
		attributes.Clear();
		attributes.Set( "Source", filterSource.Handle );
		attributes.Set( "DownsampleOutput", mip0Array );
		attributes.SetData( "EnvmapReprojection_t", reprojectionBuffer );
		attributes.SetCombo( "D_QUALITY", 0 );
		attributes.SetCombo( "D_PASS", 2 );
		var ok = drawer.Dispatch( list, filter, attributes, size, size, 6 );
		list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.General, ImageLayout.ShaderRead, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead ) );
		gpu.Submit( list );
		gpu.Destroy( mip0Array );
		return ok;
	}

	// Native clears only mip 0 of the float cube to red.
	void ClearMip0( BackendTexture cube )
	{
		var list = gpu.BeginCommandList( QueueType.Graphics, "Cube capture clear" );
		list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.ShaderRead, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
		for ( int face = 0; face < 6; face++ ) list.CopyBufferToTexture( red, 0, cube.Handle, 0, face, size, size );
		list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead ) );
		gpu.Submit( list );
	}

	/// <summary>A face of RGBA16F red, (1, 0, 0, 1).</summary>
	static byte[] RedFace( int size )
	{
		var texel = new byte[8];
		System.Buffers.Binary.BinaryPrimitives.WriteHalfLittleEndian( texel.AsSpan( 0 ), (Half)1 );
		System.Buffers.Binary.BinaryPrimitives.WriteHalfLittleEndian( texel.AsSpan( 6 ), (Half)1 );
		var face = new byte[size * size * 8];
		for ( int i = 0; i < face.Length; i += 8 ) texel.CopyTo( face, i );
		return face;
	}

	/// <summary>
	/// The finished face into mip 0 of its slice, through the staging buffer, the face's colour left in the layout its frame
	/// left it in, as its render system expects to find it next time.
	/// </summary>
	void CopyFace( int face, ViewTarget target, BackendTexture cube )
	{
		// A multisampled face is copied from its resolve, which its frame leaves as the colour it drew
		var source = target.Samples > 1 ? target.Resolved : target.Color;
		var (color, layout) = BackendDevice.Unwrap( source );
		var offset = (long)face * size * size * 8;
		var list = gpu.BeginCommandList( QueueType.Graphics, "Cube capture face copy" );
		list.Barrier( TextureBarrier.Transition( color, layout, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferRead | MemoryAccess.TransferWrite, PipelineStage.Transfer, MemoryAccess.TransferWrite );
		list.CopyTextureToBuffer( color, 0, 0, staging, offset );
		list.Barrier( new BufferBarrier { Buffer = staging, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferRead } );
		list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.ShaderRead, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, face ) );
		list.CopyBufferToTexture( staging, offset, cube.Handle, 0, face, size, size );
		list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead, face ) );
		if ( layout != ImageLayout.CopySource && layout != ImageLayout.Undefined )
			list.Barrier( TextureBarrier.Transition( color, ImageLayout.CopySource, layout, PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite ) );
		gpu.Submit( list );
		BackendDevice.SetLayout( source, layout == ImageLayout.Undefined ? ImageLayout.CopySource : layout );
	}

	// One filter output for each mip after mip 0 (Mips is 7).
	static readonly string[] FilterDestinations =
		["Destination1", "Destination2", "Destination3", "Destination4", "Destination5", "Destination6"];

	void Filter( BackendTexture cube, int quality )
	{
		if ( filter is null ) return;

		var list = gpu.BeginCommandList( QueueType.Graphics, "Cube capture filter" );
		Span<TextureViewHandle> cubeViews = stackalloc TextureViewHandle[Mips - 1];
		for ( int m = 0; m < Mips - 1; m++ ) cubeViews[m] = gpu.CreateView( cube.Handle, new TextureViewInfo { Dimension = TextureDimension.TextureCube, BaseMip = m, MipCount = 1, LayerCount = 6 } );
		Span<TextureViewHandle> mips = stackalloc TextureViewHandle[Mips];
		for ( int i = 1; i < Mips; i++ ) mips[i] = gpu.CreateView( cube.Handle, new TextureViewInfo { Dimension = TextureDimension.Texture2DArray, BaseMip = i, MipCount = 1, LayerCount = 6 } );

		// Cascaded downsample: each mip from mip i - 1, four bilinear taps a texel
		list.Barrier( Mip( cube.Handle, 1, Mips - 1, ImageLayout.ShaderRead, ImageLayout.General, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite ) );
		attributes.Clear();
		attributes.SetCombo( "D_PASS", 0 );
		attributes.SetCombo( "D_QUALITY", 0 );
		for ( int i = 1; i < Mips; i++ )
		{
			if ( i > 1 )
				list.Barrier( Mip( cube.Handle, i - 1, 1, ImageLayout.General, ImageLayout.ShaderRead, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead ) );

			var mipSize = size >> i;
			attributes.Set( "DownsampleInput", cubeViews[i - 1] );
			attributes.Set( "DownsampleOutput", mips[i] );
			attributes.Set( "Size", mipSize );
			drawer.Dispatch( list, filter, attributes, mipSize, mipSize, 6 );
		}

		// GGX, twice, each pass reading what the last left
		attributes.Clear();
		attributes.Set( "Source", filterSource.Handle );
		for ( int i = 1; i < Mips; i++ ) attributes.Set( FilterDestinations[i - 1], mips[i] );
		attributes.SetCombo( "D_QUALITY", quality );
		attributes.SetCombo( "D_PASS", 1 );
		attributes.Set( "BaseResolution", size );
		for ( int pass = 0; pass < 2; pass++ )
		{
			if ( pass == 0 )
			{
				list.Barrier( Mip( cube.Handle, 0, Mips - 1, ImageLayout.ShaderRead, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
				list.Barrier( Mip( cube.Handle, Mips - 1, 1, ImageLayout.General, ImageLayout.CopySource, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
			}
			else
			{
				list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.ShaderRead, ImageLayout.CopySource, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
				list.Barrier( Mip( cube.Handle, 1, Mips - 1, ImageLayout.General, ImageLayout.CopySource, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.Transfer, MemoryAccess.TransferRead ) );
			}
			list.Barrier( TextureBarrier.Transition( filterSource.Handle, filterSource.Layout, ImageLayout.CopyDestination, PipelineStage.AllCommands, MemoryAccess.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite ) );
			for ( int m = 0; m < Mips; m++ ) list.CopyTexture( cube.Handle, filterSource.Handle, m, 6 );
			list.Barrier( TextureBarrier.Transition( filterSource.Handle, ImageLayout.CopyDestination, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead ) );
			filterSource.Layout = ImageLayout.ShaderRead;
			list.Barrier( Mip( cube.Handle, 0, 1, ImageLayout.CopySource, ImageLayout.ShaderRead, PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.AllCommands, MemoryAccess.ShaderRead ) );
			list.Barrier( Mip( cube.Handle, 1, Mips - 1, ImageLayout.CopySource, ImageLayout.General, PipelineStage.Transfer, MemoryAccess.TransferRead, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite ) );

			drawer.Dispatch( list, filter, attributes, FilterTexels( size / 2 ), 6, 1 );
		}

		list.Barrier( Mip( cube.Handle, 1, Mips - 1, ImageLayout.General, ImageLayout.ShaderRead, PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.AllCommands, MemoryAccess.ShaderRead ) );
		gpu.Submit( list );
		cube.Layout = ImageLayout.ShaderRead;

		for ( int m = 0; m < Mips - 1; m++ ) gpu.Destroy( cubeViews[m] );
		for ( int i = 1; i < Mips; i++ ) gpu.Destroy( mips[i] );
	}

	/// <summary>Counts texels in one face from mip width <paramref name="n"/> down to a single texel.</summary>
	static int FilterTexels( int n )
	{
		var sum = 0;
		for ( int i = 1; i <= n; i *= 2 ) sum += i * i;
		return sum;
	}

	static TextureBarrier Mip( TextureHandle texture, int baseMip, int mipCount, ImageLayout from, ImageLayout to, PipelineStage sourceStage, MemoryAccess sourceAccess, PipelineStage destinationStage, MemoryAccess destinationAccess, int layer = -1 ) => new()
	{
		Texture = texture,
		OldLayout = from,
		NewLayout = to,
		SourceStage = sourceStage,
		SourceAccess = sourceAccess,
		DestinationStage = destinationStage,
		DestinationAccess = destinationAccess,
		BaseMip = baseMip,
		MipCount = mipCount,
		BaseLayer = layer < 0 ? 0 : layer,
		LayerCount = layer < 0 ? 0 : 1,
	};

	/// <summary>Free the faces' render systems and targets, the staging buffers and the filter's copy, once the GPU is idle.</summary>
	public void Dispose()
	{
		gpu.WaitIdle();
		foreach ( var face in faces ) face?.Dispose();
		foreach ( var target in targets ) target?.Dispose();
		filterSource.Dispose();
		work?.Dispose();
		gpu.Destroy( staging );
		gpu.Destroy( red );
		drawer.Dispose();
	}
}
