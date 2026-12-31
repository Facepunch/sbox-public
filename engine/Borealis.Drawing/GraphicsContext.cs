using Borealis.Vulkan;
using Borealis.Shaders;
using System.Runtime.InteropServices;
using Num = System.Numerics;

namespace Borealis.Backend;

/// <summary>Records immediate draws, dispatches and copies into one command list. The context tracks texture layouts and opens rendering scopes on demand.</summary>
/// <remarks>
/// Layouts are tracked per texture, not per mip, and recording order is assumed to be submission order, as
/// the host assumes. Textures this context didn't create are taken to be in
/// <see cref="ImageLayout.ShaderRead"/> when it first sees them, unless <see cref="Track"/> says otherwise.
/// </remarks>
public sealed class GraphicsContext
{
	readonly Device gpu;
	readonly ShaderDrawer drawer;
	readonly Dictionary<TextureHandle, ImageLayout> layouts = new();
	readonly Dictionary<(TextureHandle Texture, int Mip, int Layer), TextureViewHandle> mipViews = new();

	// Changes to attachment bindings or to non-readable layouts invalidate the readable sets.
	int layoutEpoch;
	const int ReadableKept = 4;
	readonly ShaderAttributes[] readableSets = new ShaderAttributes[ReadableKept];
	readonly int[] readableRevisions = new int[ReadableKept], readableEpochs = new int[ReadableKept];

	// A storage image can stay in General across accesses and still need a write barrier.
	readonly HashSet<TextureHandle> storageWrites = new();

	// Two variants can bind the same attribute names with different access.
	readonly ShaderVariant[] readableVariants = new ShaderVariant[ReadableKept];
	int readableNext;

	Format targetFormat, depthFormat;
	int targetSamples;
	readonly List<TextureHandle> owned = new();
	BufferHandle quadIndices;
	bool rendering;

	/// <summary>The list everything records into.</summary>
	public CommandList List { get; private set; }

	/// <summary>The bound colour target; default when none is.</summary>
	public TextureHandle Target { get; private set; }

	/// <summary>Bound depth target and optional stencil, or default. Depth-only rendering always attaches it. Colour draws attach it when their state uses depth or stencil.</summary>
	public TextureHandle Depth { get; private set; }

	/// <summary>The array layer or cube face of <see cref="Depth"/> drawn to: a shadow map's slice.</summary>
	public int DepthSlice { get; private set; }

	/// <summary>Requested shader mode. Null selects the first mode. Draws skip shaders that lack the requested mode.</summary>
	public string Mode { get; set; }

	enum DepthUse { None, ReadOnly, Write }
	DepthUse scopeDepth;

	// Sampled attachment mips use ShaderRead for the scope and return to the attachment layout at its end.
	ulong scopeTargetMips, scopeDepthMips;

	// Storage writes to nonzero colour mips use General for the scope.
	ulong scopeTargetStorageMips;

	/// <summary>Where draws land in the target, and what shaders read as <c>Source( Viewport )</c>: x, y, width, height.</summary>
	public Num.Vector4 Viewport { get; set; }

	(TextureHandle Target, Num.Vector4 Rect) clip;

	/// <summary>
	/// Keep draws into <paramref name="target"/> inside <paramref name="rect"/> (x, y, width, height) until
	/// <see cref="Unclip"/> or the next list. Draws into other targets aren't affected.
	/// </summary>
	public void ClipTo( TextureHandle target, Num.Vector4 rect )
	{
		clip = (target, rect);
		UpdateClip();
	}

	/// <summary>End what <see cref="ClipTo"/> began.</summary>
	public void Unclip()
	{
		clip = default;
		UpdateClip();
	}

	void UpdateClip() => drawer.Clip = clip.Target.IsValid && clip.Target == Target ? clip.Rect : null;

	/// <summary>Draws issued, for reports.</summary>
	public int Draws { get; private set; }

	/// <summary>A context recording into <paramref name="list"/>.</summary>
	public GraphicsContext( Device gpu, ShaderDrawer drawer, CommandList list )
	{
		this.gpu = gpu;
		this.drawer = drawer;
		List = list;
	}

	/// <summary>The drawer binding shaders.</summary>
	public ShaderDrawer Drawer => drawer;

	/// <summary>Start recording a new list without a target. Submit lists in recording order because texture layouts carry over.</summary>
	public void Begin( CommandList list )
	{
		List = list;
		rendering = false;
		scopeTargetMips = scopeDepthMips = scopeTargetStorageMips = 0;
		scopeMixed.Clear();
		drawMixed.Clear();
		Target = default;
		Depth = default;
		DepthSlice = 0;
		SrgbWrite = false;
		Viewport = default;
		Unclip();
		dispatched.Clear();
		deferredChain = default;
		ReleaseIdleScratch();
	}

	/// <summary>Minimum idle time before a target-sized scratch texture can be released. The device frame threshold must also be met.</summary>
	internal static double ScratchIdleSeconds { get; set; } = 20;

	internal static ulong ScratchIdleFrames { get; set; } = 120;

	// Idle age is measured in both Stopwatch ticks and device frames.
	long resolvedUsed, copyUsed, scratchChecked;
	ulong resolvedFrame, copyFrame;

	internal int ScratchTextures => (resolvedTarget.IsValid ? 1 : 0) + (targetCopy.IsValid ? 1 : 0);

	void ReleaseIdleScratch()
	{
		if ( !resolvedTarget.IsValid && !targetCopy.IsValid ) return;
		var now = System.Diagnostics.Stopwatch.GetTimestamp();
		if ( (now - scratchChecked) < System.Diagnostics.Stopwatch.Frequency * Math.Min( ScratchIdleSeconds, 1 ) ) return;
		scratchChecked = now;
		DropIfIdle( ref resolvedTarget, resolvedUsed, resolvedFrame, now );
		DropIfIdle( ref targetCopy, copyUsed, copyFrame, now );
	}

	void DropIfIdle( ref TextureHandle texture, long used, ulong frame, long now )
	{
		if ( !texture.IsValid || System.Diagnostics.Stopwatch.GetElapsedTime( used, now ).TotalSeconds < ScratchIdleSeconds || gpu.FrameNumber - Math.Min( frame, gpu.FrameNumber ) < ScratchIdleFrames ) return;
		owned.Remove( texture );
		Forget( texture );
		gpu.Destroy( texture );
		texture = default;
	}

	/// <summary>Tracked layout of a texture, or ShaderRead for an untracked texture.</summary>
	public ImageLayout LayoutOf( TextureHandle texture ) => layouts.TryGetValue( texture, out var layout ) ? layout : ImageLayout.ShaderRead;

	/// <summary>Record the layout of a texture used outside this context.</summary>
	public void Track( TextureHandle texture, ImageLayout layout )
	{
		layouts[texture] = layout;
		if ( layout != ImageLayout.ShaderRead ) layoutEpoch++;
	}

	/// <summary>Close the rendering scope and transition the texture for native work in <see cref="List"/>. Mark native writes with <paramref name="written"/> so later draws can sample the result.</summary>
	public void PrepareNative( TextureHandle texture, ImageLayout layout, bool written )
	{
		EndScope();
		Transition( texture, layout );
		if ( written ) dispatched.Add( texture );
	}

	/// <summary>Stop tracking a texture that's about to be destroyed, and destroy the views made of it.</summary>
	public void Forget( TextureHandle texture )
	{
		layouts.Remove( texture );
		dispatched.Remove( texture );
		storageWrites.Remove( texture );
		foreach ( var (key, view) in mipViews )
		{
			if ( key.Texture != texture ) continue;
			gpu.Destroy( view );
			viewMips.Remove( view );
			mipViews.Remove( key );
		}

		foreach ( var (key, view) in bindlessViews )
		{
			if ( key.Texture != texture ) continue;
			gpu.Destroy( view );
			bindlessViews.Remove( key );
		}
	}

	/// <summary>
	/// A 2D colour target that can also be sampled, copied and written by compute (for its mips), owned by this
	/// context until <see cref="Release"/>. Its contents start undefined.
	/// </summary>
	public TextureHandle CreateTarget( int width, int height, Format format, int mips = 1, string name = null )
	{
		var info = TextureInfo.RenderTarget( width, height, format, name: name );
		info.Mips = Math.Max( mips, 1 );
		info.Usage |= TextureUsage.Storage;
		var texture = gpu.CreateTexture( info );
		Track( texture, ImageLayout.Undefined );
		owned.Add( texture );
		return texture;
	}

	/// <summary>
	/// Bind <paramref name="texture"/> as the colour target, with the viewport covering it, as setting
	/// <c>Graphics.RenderTarget</c> does.
	/// </summary>
	public void SetTarget( TextureHandle texture ) => SetTarget( texture, default );

	/// <summary>
	/// Bind <paramref name="texture"/> as the colour target and <paramref name="depth"/> (default for none) as its depth, with
	/// the viewport covering the colour, as setting <c>Graphics.RenderTarget</c> to a target with both does.
	/// </summary>
	public void SetTarget( TextureHandle texture, TextureHandle depth ) => SetTarget( texture, depth, false );

	/// <summary>
	/// <see cref="SetTarget(TextureHandle, TextureHandle)"/>, writing the colour through its sRGB view when
	/// <paramref name="srgb"/> and its format has one: the hardware encodes what's drawn, as a Source 2 target with sRGB
	/// writes does.
	/// </summary>
	public void SetTarget( TextureHandle texture, TextureHandle depth, bool srgb ) => SetTarget( texture, depth, srgb, 0 );

	/// <summary>
	/// <see cref="SetTarget(TextureHandle, TextureHandle, bool)"/>, drawing into layer <paramref name="depthSlice"/> of the
	/// depth. <paramref name="texture"/> may be default with a depth: drawing into depth alone, the viewport covering it.
	/// </summary>
	public void SetTarget( TextureHandle texture, TextureHandle depth, bool srgb, int depthSlice )
	{
		if ( !texture.IsValid && !depth.IsValid ) throw new ArgumentException( "Neither a colour nor a depth target" );
		if ( Binds( texture, depth, srgb, depthSlice ) ) return;
		srgb = WritesSrgb( texture, srgb );
		EndScope();
		if ( Target != texture || Depth != depth ) layoutEpoch++;
		Target = texture;
		Depth = depth;
		DepthSlice = depthSlice;
		SrgbWrite = srgb;
		UpdateClip();
		var info = gpu.InfoOf( texture.IsValid ? texture : depth );
		Viewport = new Num.Vector4( 0, 0, info.Width, info.Height );
		targetFormat = !texture.IsValid ? Format.Unknown : srgb ? info.Format.Srgb() : info.Format;
		targetSamples = info.Samples;
		depthFormat = depth.IsValid ? gpu.InfoOf( depth ).Format : Format.Unknown;
	}

	/// <summary>
	/// Whether <see cref="SetTarget(TextureHandle, TextureHandle, bool, int)"/> with these would change nothing: the same
	/// targets and slice, and the same sRGB writes once asking for them on a format with no sRGB view is taken as none.
	/// </summary>
	public bool Binds( TextureHandle texture, TextureHandle depth, bool srgb, int depthSlice )
		=> Target == texture && Depth == depth && DepthSlice == depthSlice && SrgbWrite == WritesSrgb( texture, srgb );

	// sRGB writes as a target binds them: only where its format has an sRGB view
	bool WritesSrgb( TextureHandle texture, bool srgb ) => srgb && texture.IsValid && gpu.InfoOf( texture ).Format.HasSrgb();

	/// <summary>Whether the colour target is written through its sRGB view (<see cref="SetTarget(TextureHandle, TextureHandle, bool)"/>).</summary>
	public bool SrgbWrite { get; private set; }

	/// <summary>Fill the whole target with <paramref name="color"/>. Nothing with depth alone bound.</summary>
	public void Clear( Num.Vector4 color )
	{
		if ( !Target.IsValid ) return;
		EndScope();
		TransitionForWrite( Target, ImageLayout.CopyDestination );
		List.ClearTexture( Target, color );
	}

	/// <summary>
	/// Clear the bound depth to 0 (the far plane: depth is reversed, as native's clears it) and its stencil to 0, as
	/// <c>Graphics.Clear</c> asked to clear depth or stencil does. Nothing without a depth bound.
	/// </summary>
	public void ClearDepth()
	{
		if ( !Depth.IsValid ) return;
		EndScope();
		TransitionForWrite( Depth, ImageLayout.DepthTarget );
		var depth = new DepthTarget { Texture = Depth, Layer = DepthSlice, Load = LoadOp.Clear, Store = StoreOp.Store };
		if ( Target.IsValid )
		{
			TransitionForWrite( Target, ImageLayout.ColorTarget );
			List.BeginRendering( [new ColorTarget { Texture = Target, Load = LoadOp.Load, Store = StoreOp.Store, Srgb = SrgbWrite }], depth );
		}
		else List.BeginRendering( [], depth );
		List.EndRendering();
	}

	/// <summary>
	/// Draw <paramref name="instances"/> instances of a quad (indices 0, 1, 2, 0, 2, 3) into the target, as
	/// <c>Graphics.DrawIndexedInstanced</c> does with the painter's quad index buffer.
	/// </summary>
	public bool DrawQuadInstances( ShaderFile shader, ShaderAttributes attributes, int instances )
	{
		if ( !quadIndices.IsValid )
		{
			quadIndices = gpu.CreateBuffer( new BufferInfo { Size = 6 * 4, Usage = BufferUsage.Index, Name = "Quad indices" } );
			gpu.WriteBuffer<uint>( quadIndices, [0, 1, 2, 0, 2, 3] );
		}

		return DrawIndexedInstanced( shader, attributes, quadIndices, 6, instances );
	}

	/// <summary>Draw <paramref name="instances"/> instances of <paramref name="indexCount"/> 32-bit indices into the target.</summary>
	public bool DrawIndexedInstanced( ShaderFile shader, ShaderAttributes attributes, BufferHandle indices, int indexCount, int instances )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode );
		Draws++;
		return Drawn( attributes, drawer.DrawIndexedInstanced( List, shader, attributes, targetFormat, depth, targetSamples, indices, indexCount, instances, Viewport, mode ) );
	}

	/// <summary>
	/// Draw a screen-space rectangle (x, y, width, height) in one colour, as <c>Graphics.DrawQuad</c> does: four
	/// <see cref="VertexStreamLayout.EngineVertex"/>es as a strip, uvs 0..1. <paramref name="color"/> is the vertex
	/// colour's four bytes, red in the lowest, as the engine's <c>Color32</c> holds them.
	/// </summary>
	public bool DrawQuad( ShaderFile shader, ShaderAttributes attributes, Num.Vector4 rect, uint color )
	{
		var c = new Rgba( color );
		ReadOnlySpan<EngineVertex> vertices =
		[
			new( new Num.Vector3( rect.X, rect.Y, 0 ), c, new Num.Vector4( 0, 0, 0, 0 ) ),
			new( new Num.Vector3( rect.X + rect.Z, rect.Y, 0 ), c, new Num.Vector4( 1, 0, 0, 0 ) ),
			new( new Num.Vector3( rect.X, rect.Y + rect.W, 0 ), c, new Num.Vector4( 0, 1, 0, 0 ) ),
			new( new Num.Vector3( rect.X + rect.Z, rect.Y + rect.W, 0 ), c, new Num.Vector4( 1, 1, 0, 0 ) ),
		];

		return DrawVertices( shader, attributes, MemoryMarshal.AsBytes( vertices ), VertexStreamLayout.EngineVertex, 4, PrimitiveTopology.TriangleStrip );
	}

	/// <summary>
	/// Whether drawing <paramref name="shader"/> with <paramref name="attributes"/> would test or write depth: the render state of
	/// the variant the draw would pick, depth bound or not. For a target whose depth is bound only when a draw needs it.
	/// </summary>
	public bool WouldUseDepth( ShaderFile shader, ShaderAttributes attributes )
	{
		if ( shader is null || !ModeOf( shader, out var mode ) ) return false;
		return drawer.Variant( shader, attributes, mode )?.State is { } state && (state.DepthTest || state.DepthWrite);
	}

	/// <summary>
	/// Draw <paramref name="count"/> vertices of <paramref name="layout"/> from the CPU into the target, as the engine's
	/// <c>Graphics.Draw</c> does with vertices it's handed.
	/// </summary>
	public bool DrawVertices( ShaderFile shader, ShaderAttributes attributes, ReadOnlySpan<byte> vertices, VertexStreamLayout layout, int count, PrimitiveTopology topology )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode );

		// Bounds checks on per-instance streams can include a whole primitive at the last vertex.
		var upload = List.AllocateUpload( vertices.Length + 3 * layout.Stride, 16 );
		vertices.CopyTo( upload.Data );
		Draws++;

		EnsureTransform( attributes );
		return Drawn( attributes, drawer.Draw( List, shader, attributes, targetFormat, depth, targetSamples, upload.Buffer, upload.Offset, layout, count, topology, Viewport, mode ) );
	}

	/// <summary>
	/// Draw <paramref name="count"/> vertices of <paramref name="layout"/> from <paramref name="vertices"/> at
	/// <paramref name="offset"/> into the target, as <see cref="DrawVertices"/> draws CPU vertices: for one that expands
	/// primitives, the buffer holds a primitive's worth past the last.
	/// </summary>
	public bool DrawBuffer( ShaderFile shader, ShaderAttributes attributes, BufferHandle vertices, long offset, VertexStreamLayout layout, int count, PrimitiveTopology topology )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode );
		Draws++;
		EnsureTransform( attributes );
		return Drawn( attributes, drawer.Draw( List, shader, attributes, targetFormat, depth, targetSamples, vertices, offset, layout, count, topology, Viewport, mode ) );
	}

	/// <summary>
	/// Draw <paramref name="instances"/> instances of a model's draw call into the target: <paramref name="indexCount"/>
	/// 32-bit indices from <paramref name="firstIndex"/>, its vertices of <paramref name="layout"/> in
	/// <paramref name="vertices"/> from <paramref name="baseVertex"/>, as <c>Graphics.DrawModelInstanced</c> draws a model.
	/// With the identity transform unless the draw sets its own, as <see cref="DrawVertices"/>.
	/// </summary>
	public bool DrawIndexed( ShaderFile shader, ShaderAttributes attributes, BufferHandle vertices, VertexStreamLayout layout, BufferHandle indices, int firstIndex, int indexCount, int baseVertex, int instances )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode );
		Draws++;
		EnsureTransform( attributes );
		return Drawn( attributes, drawer.DrawIndexed( List, shader, attributes, targetFormat, depth, targetSamples, vertices, layout, indices, firstIndex, indexCount, baseVertex, instances, Viewport, mode ) );
	}

	/// <summary>Draw vertex-buffer, indexed or indirect geometry with the supplied transform, defaulting to identity.</summary>
	public bool Draw( ShaderFile shader, ShaderAttributes attributes, in GeometryDraw draw )
	{
		if ( !ModeOf( shader, out var mode ) || !HasTarget( shader ) ) return false;
		var depth = BeginScope( shader, attributes, mode );
		Draws++;
		EnsureTransform( attributes );
		return Drawn( attributes, drawer.Draw( List, shader, attributes, targetFormat, depth, targetSamples, draw, Viewport, mode ) );
	}

	/// <summary>Draw geometry with a surface material in the current <see cref="Mode"/>. The transform defaults to identity.</summary>
	public bool DrawSurface( IGeometryShader material, ShaderAttributes attributes, in GeometryDraw draw )
	{
		if ( !Target.IsValid && !Depth.IsValid ) return false;
		var depth = BeginScope( material, attributes );
		EnsureTransform( attributes );
		if ( !drawer.DrawSurface( List, material, attributes, targetFormat, depth, targetSamples, draw, Viewport, Mode ) ) return false;
		Draws++;
		return true;
	}

	/// <summary>
	/// <see cref="DrawSurface(IGeometryShader, ShaderAttributes, in GeometryDraw)"/> of <paramref name="count"/> vertices of
	/// <paramref name="layout"/> from the CPU, as <see cref="DrawVertices"/> draws them for a shader.
	/// </summary>
	public bool DrawSurfaceVertices( IGeometryShader material, ShaderAttributes attributes, ReadOnlySpan<byte> vertices, VertexStreamLayout layout, int count, PrimitiveTopology topology )
	{
		if ( !Target.IsValid && !Depth.IsValid ) return false;
		var upload = List.AllocateUpload( vertices.Length, 16 );
		vertices.CopyTo( upload.Data );
		return DrawSurface( material, attributes, new GeometryDraw { Vertices = upload.Buffer, VertexOffset = upload.Offset, Layout = layout, Count = count, Topology = topology } );
	}

	/// <summary>Said once, the first time a draw is skipped for having no target (<see cref="HasTarget"/>).</summary>
	public Action<string> Warn { get; set; } = message => Console.WriteLine( message );

	bool warnedNoTarget;

	/// <summary>Skip draws without attachments and warn once.</summary>
	bool HasTarget( ShaderFile shader )
	{
		if ( Target.IsValid || Depth.IsValid ) return true;
		if ( !warnedNoTarget )
		{
			warnedNoTarget = true;
			Warn?.Invoke( $"Borealis.Vulkan: skipped draw of {shader.Name} with no target bound" );
		}

		return false;
	}

	/// <summary>Whether the draw reads SV_InstanceID and therefore depends on instance numbering. Returns true if the shader's use is unknown.</summary>
	public bool ReadsInstanceIndex( ShaderFile shader, IGeometryShader surface, ShaderAttributes attributes )
	{
		if ( surface is not null ) return drawer.SurfaceReadsInstanceIndex( surface, attributes, targetFormat, Mode );
		return shader is null || !ModeOf( shader, out var mode ) || drawer.ReadsInstanceIndex( shader, attributes, mode );
	}

	bool ModeOf( ShaderFile shader, out string mode )
	{
		mode = null;
		if ( Mode is null ) return true;
		var modes = shader.Modes;
		for ( int i = 0; i < modes.Count; i++ )
		{
			var candidate = modes[i];
			if ( !string.Equals( candidate.Name, Mode, StringComparison.OrdinalIgnoreCase ) ) continue;
			mode = candidate.Name;
			return true;
		}

		// The error shader draws every mode with its one (ShaderFile.Mode)
		if ( !shader.IsErrorShader || shader.Modes.Count == 0 ) return false;
		mode = shader.Modes[0].Name;
		return true;
	}

	/// <summary>
	/// Count the samples that pass into occlusion query <paramref name="query"/> without binding any attachments. Auto
	/// exposure's <c>tonemap_query</c> has colour writes and depth testing off; its extent is the bound colour target's.
	/// </summary>
	public bool DrawCounted( ShaderFile shader, ShaderAttributes attributes, ReadOnlySpan<byte> vertices, VertexStreamLayout layout, int count, PrimitiveTopology topology, OcclusionQueries queries, int query )
	{
		if ( !Target.IsValid ) throw new InvalidOperationException( "No colour target is bound." );
		EndScope();

		foreach ( var (_, value) in attributes.Values )
		{
			if ( value is TextureHandle texture ) Transition( texture, ImageLayout.ShaderRead );
		}

		var info = gpu.InfoOf( Target );
		List.ResetQueries( queries, query, 1 );
		List.BeginRenderingWithoutAttachments( info.Width, info.Height );

		var upload = List.AllocateUpload( vertices.Length, 16 );
		vertices.CopyTo( upload.Data );
		List.BeginQuery( queries, query );
		Draws++;
		var drawn = drawer.Draw( List, shader, attributes, Format.Unknown, 1, upload.Buffer, upload.Offset, layout, count, topology, Viewport );
		List.EndQuery( queries, query );
		List.EndRendering();
		return drawn;
	}

	/// <summary>Fill a whole texture with <paramref name="color"/>, bound or not.</summary>
	public void ClearTexture( TextureHandle texture, Num.Vector4 color )
	{
		EndScope();
		TransitionForWrite( texture, ImageLayout.CopyDestination );
		List.ClearTexture( texture, color );
	}

	/// <summary>
	/// Copy the viewport's part of the target into mip 0 of <paramref name="destination"/>, from its corner, as
	/// <c>Graphics.GrabFrameTexture</c> resolves the frame into a texture of its own.
	/// </summary>
	public void CopyTarget( TextureHandle destination )
	{
		EndScope();
		Transition( Target, ImageLayout.CopySource );

		// Blits require a single sample. Resolve directly when the destination matches the whole target and can take the resolve.
		var source = Target;
		var info = gpu.InfoOf( Target );
		if ( info.Samples > 1 && ResolvesInto( info, destination ) && (!Weighted( info ) || TakesWeighted( destination )) )
		{
			ResolveTarget( info, destination );
			return;
		}

		if ( info.Samples > 1 ) source = ResolvedTarget( info );

		// A destination already in CopyDestination (cleared, or copied into) still needs its last write finished first
		TransitionForWrite( destination, ImageLayout.CopyDestination );

		// During a resize the viewport can extend outside the target. Clear uncovered destination texels before generating mips.
		var to = gpu.InfoOf( destination );
		var (fromX, toX, width) = CopySpan( Viewport.X, Viewport.Z, info.Width, to.Width );
		var (fromY, toY, height) = CopySpan( Viewport.Y, Viewport.W, info.Height, to.Height );
		if ( width < Footprint( Viewport.Z, to.Width ) || height < Footprint( Viewport.W, to.Height ) )
		{
			List.ClearTextureMip( destination, default, 0 );
			if ( width == 0 || height == 0 ) return;
			TransitionForWrite( destination, ImageLayout.CopyDestination );
		}

		if ( width > 0 && height > 0 ) List.Blit( source, (fromX, fromY, width, height), destination, (toX, toY, width, height), Filter.Nearest );
	}

	/// <summary>A multisampled target (<paramref name="info"/>) resolved into a texture of its size and format kept for it, ready to copy from.</summary>
	TextureHandle ResolvedTarget( in TextureInfo info )
	{
		if ( !resolvedTarget.IsValid || gpu.InfoOf( resolvedTarget ) is var kept && (kept.Width != info.Width || kept.Height != info.Height || kept.Format != info.Format) )
		{
			if ( resolvedTarget.IsValid )
			{
				owned.Remove( resolvedTarget );
				layouts.Remove( resolvedTarget );
				gpu.Destroy( resolvedTarget );
			}

			resolvedTarget = gpu.CreateTexture( Resolvable( TextureInfo.RenderTarget( info.Width, info.Height, info.Format, name: "Resolved target" ) ) );
			Track( resolvedTarget, ImageLayout.Undefined );
			owned.Add( resolvedTarget );
		}

		resolvedUsed = System.Diagnostics.Stopwatch.GetTimestamp();
		resolvedFrame = gpu.FrameNumber;
		ResolveTarget( info, resolvedTarget );
		Transition( resolvedTarget, ImageLayout.CopySource );
		return resolvedTarget;
	}

	/// <summary>
	/// The tonemap-weighted resolve (<c>msaa_resolve_cs</c>) a multisampled HDR colour target is resolved with, which weights
	/// each sample by its brightness at <see cref="ResolveViewConstants"/>' exposure, so an edge resolves to about what averaging
	/// after the tonemapper gives (Karis). Null, or a target that isn't HDR colour, resolves as the hardware averages.
	/// </summary>
	public ShaderFile WeightedResolve { get; set; }

	/// <summary>The view constants (<c>PerViewConstantBuffer_t</c>) of the frame being drawn; null outside one, where targets resolve as the hardware averages.</summary>
	public byte[] ResolveViewConstants { get; set; }

	/// <summary>Whether the target (<paramref name="info"/>) is multisampled HDR colour <see cref="WeightedResolve"/> resolves.</summary>
	bool Weighted( in TextureInfo info ) => WeightedResolve is not null && ResolveViewConstants is not null && info.Samples > 1 && IsHdrColor( info.Format ) && (info.Usage & TextureUsage.Sampled) != 0;

	/// <summary>Whether <paramref name="destination"/> is HDR colour compute can write a weighted resolve into.</summary>
	bool TakesWeighted( TextureHandle destination )
	{
		var to = gpu.InfoOf( destination );
		return IsHdrColor( to.Format ) && (to.Usage & TextureUsage.Storage) != 0;
	}

	static bool IsHdrColor( Format format ) => format is Format.RGBA16Float or Format.RGBA32Float;

	/// <summary>A texture this context resolves the target into, which compute writes when the resolve is weighted.</summary>
	static TextureInfo Resolvable( TextureInfo info )
	{
		if ( IsHdrColor( info.Format ) ) info.Usage |= TextureUsage.Storage;
		return info;
	}

	/// <summary>
	/// Resolve the whole multisampled target (<paramref name="info"/>) into the first mip of <paramref name="destination"/>, its size:
	/// weighted (<see cref="WeightedResolve"/>) where both can be, else the hardware's average. The destination's layout is tracked.
	/// </summary>
	void ResolveTarget( in TextureInfo info, TextureHandle destination )
	{
		if ( Weighted( info ) && TakesWeighted( destination ) )
		{
			var attributes = PassAttributes();
			attributes.Set( "ResolveSource", Target );
			attributes.Set( "ResolveOutput", destination );
			attributes.Set( "ResolveRegion", 0, 0, info.Width, info.Height );
			attributes.SetData( "PerViewConstantBuffer_t", ResolveViewConstants );
			if ( Dispatch( WeightedResolve, attributes, info.Width, info.Height, 1 ) ) return;
		}

		EndScope();
		Transition( Target, ImageLayout.CopySource );
		TransitionForWrite( destination, ImageLayout.CopyDestination );
		List.ResolveTexture( Target, destination );
	}

	/// <summary>Clip one viewport axis against both images. The viewport origin maps to destination texel zero.</summary>
	internal static (int From, int To, int Size) CopySpan( float origin, float size, int source, int destination )
	{
		long start = (long)origin, end = start + Math.Max( (long)size, 0 );
		long from = Math.Clamp( start, 0, source ), until = Math.Clamp( end, 0, source );
		long to = from - start, toEnd = Math.Min( until - start, destination );
		return toEnd > to ? ((int)from, (int)to, (int)(toEnd - to)) : (0, 0, 0);
	}

	static int Footprint( float size, int destination ) => (int)Math.Clamp( (long)size, 0, destination );

	/// <summary>
	/// Whether the viewport is the whole of a multisampled target (<paramref name="info"/>) and <paramref name="destination"/>'s
	/// first mip is its size and format, single-sampled and of one layer, so the target resolves straight into it.
	/// </summary>
	bool ResolvesInto( in TextureInfo info, TextureHandle destination )
	{
		if ( Viewport.X != 0 || Viewport.Y != 0 || (int)Viewport.Z != info.Width || (int)Viewport.W != info.Height ) return false;
		var to = gpu.InfoOf( destination );
		return to.Width == info.Width && to.Height == info.Height && to.Format == info.Format && to.Samples <= 1 && to.Layers <= 1 && to.Dimension == TextureDimension.Texture2D;
	}

	// A multisampled target's colour resolved for CopyTarget
	TextureHandle resolvedTarget;

	// Restore bindings after feedback draws. A default view represents the whole target.
	TextureHandle targetCopy;
	readonly List<(string Name, TextureViewHandle View)> sampledTargets = new();

	/// <summary>
	/// The target copied (resolved, if it's multisampled) into a texture of its size, format and mips kept for it, readable:
	/// every mip with <paramref name="allMips"/> (a binding of the whole target), else mip 0 alone (views of that mip).
	/// </summary>
	TextureHandle TargetCopy( bool allMips )
	{
		EndScope();
		var info = gpu.InfoOf( Target );
		var mips = info.Samples > 1 ? 1 : Math.Max( info.Mips, 1 );
		if ( !targetCopy.IsValid || gpu.InfoOf( targetCopy ) is var kept && (kept.Width != info.Width || kept.Height != info.Height || kept.Format != info.Format || kept.Mips != mips) )
		{
			if ( targetCopy.IsValid )
			{
				owned.Remove( targetCopy );
				Forget( targetCopy );
				gpu.Destroy( targetCopy );
			}

			var copyInfo = Resolvable( TextureInfo.RenderTarget( info.Width, info.Height, info.Format, name: "Sampled target" ) );
			copyInfo.Mips = mips;
			targetCopy = gpu.CreateTexture( copyInfo );
			Track( targetCopy, ImageLayout.Undefined );
			owned.Add( targetCopy );
		}

		copyUsed = System.Diagnostics.Stopwatch.GetTimestamp();
		copyFrame = gpu.FrameNumber;
		if ( info.Samples > 1 ) ResolveTarget( info, targetCopy );
		else
		{
			Transition( Target, ImageLayout.CopySource );
			TransitionForWrite( targetCopy, ImageLayout.CopyDestination );
			for ( int mip = 0; mip < (allMips ? mips : 1); mip++ ) List.CopyTexture( Target, targetCopy, mip, 1 );
		}

		Transition( targetCopy, ImageLayout.ShaderRead );
		return targetCopy;
	}

	/// <summary>After a draw: the attributes a copy of the target stood in for (<see cref="TargetCopy"/>) are the target again.</summary>
	bool Drawn( ShaderAttributes attributes, bool drawn )
	{
		if ( sampledTargets.Count == 0 ) return drawn;
		foreach ( var (name, view) in sampledTargets )
		{
			if ( view.IsValid ) attributes.Set( name, view );
			else attributes.Set( name, Target );
		}

		sampledTargets.Clear();
		return drawn;
	}

	/// <summary>
	/// Dispatch outside rendering, with storage mips in General and sampled mips in ShaderRead. Mixed-access textures return to General afterward.
	/// Use <see cref="ShaderAttributes.SetBindless"/> to declare bindless mip ranges. Without declarations, access is inferred from the shader's bindless arrays.
	/// </summary>
	public bool Dispatch( ShaderFile shader, ShaderAttributes attributes, int x, int y, int z )
	{
		var variant = drawer.Variant( shader, attributes );
		if ( !PrepareDispatch( variant, attributes ) ) return false;
		drawer.BindlessSlots = bindlessSlots ??= SlotOf;
		var done = drawer.Dispatch( List, variant, attributes, x, y, z );
		EndDispatch();
		return done;
	}

	/// <summary>Whether the last dispatch's shader variant was still being made when it was asked for.</summary>
	public bool DispatchPending => drawer.VariantPending;

	/// <summary>
	/// As <see cref="Dispatch"/>, over the thread groups <paramref name="arguments"/> holds at <paramref name="offset"/> bytes,
	/// written by an earlier pass (a barrier after that pass makes them visible, as native needs one).
	/// </summary>
	public bool DispatchIndirect( ShaderFile shader, ShaderAttributes attributes, BufferHandle arguments, long offset )
	{
		var variant = drawer.Variant( shader, attributes );
		if ( !PrepareDispatch( variant, attributes ) ) return false;
		drawer.BindlessSlots = bindlessSlots ??= SlotOf;
		var done = drawer.DispatchIndirect( List, variant, attributes, arguments, offset );
		EndDispatch();
		return done;
	}

	/// <summary>Collect per-mip accesses before issuing transitions so aliases of the same texture agree on a layout.</summary>
	bool PrepareDispatch( ShaderVariant variant, ShaderAttributes attributes )
	{
		EndScope();
		if ( variant is null ) return true;
		if ( deferredChain.Chain.IsValid ) BuildDeferredChainFor( attributes, null, variant, null );

		foreach ( var resource in variant.ResourceSpan )
		{
			if ( resource.Kind is not (ShaderResourceKind.Texture or ShaderResourceKind.StorageTexture) || resource.Variable is not { } variable ) continue;
			var value = attributes.Get( variable.BindingId );

			if ( value is TextureViewHandle view && viewMips.TryGetValue( view, out var mip ) )
			{
				dispatchLayouts[mip.Texture] = ImageLayout.General;
				Plan( mip.Texture, resource.Kind == ShaderResourceKind.Texture ? 1UL << mip.Mip : 0, resource.Kind == ShaderResourceKind.StorageTexture ? 1UL << mip.Mip : 0 );
				continue;
			}

			if ( value is not TextureHandle texture ) continue;
			if ( resource.Kind == ShaderResourceKind.StorageTexture )
			{
				dispatchLayouts[texture] = ImageLayout.General;
				Plan( texture, 0, 1 );
			}
			else
			{
				if ( dispatchLayouts.GetValueOrDefault( texture ) != ImageLayout.General ) dispatchLayouts[texture] = ImageLayout.ShaderRead;
				Plan( texture, AllMips( gpu.InfoOf( texture ).Mips ), 0 );
			}
		}

		var declared = false;
		foreach ( var (name, value) in attributes.Values )
		{
			if ( value is not BindlessTexture bindless ) continue;
			declared = true;
			if ( !Declared( name, bindless ) )
			{
				dispatchLayouts.Clear();
				dispatchPlan.Clear();
				return false;
			}

			var mips = gpu.InfoOf( bindless.Texture ).Mips;
			if ( bindless.Access == BindlessAccess.Storage )
			{
				dispatchLayouts[bindless.Texture] = ImageLayout.General;
				Plan( bindless.Texture, 0, bindless.Mask( mips ) );
			}
			else
			{
				if ( dispatchLayouts.GetValueOrDefault( bindless.Texture ) != ImageLayout.General ) dispatchLayouts[bindless.Texture] = ImageLayout.ShaderRead;
				Plan( bindless.Texture, bindless.Mask( mips ), 0 );
			}
		}

		// A mip both sampled and written can't be in the layouts both descriptors say (a sampled one, named or bindless, is
		// read-only; a storage one General), so such a dispatch is refused. Sampled mips of a texture written elsewhere go
		// to ShaderRead for the dispatch.
		foreach ( var (texture, (read, written)) in dispatchPlan )
		{
			if ( dispatchLayouts.GetValueOrDefault( texture ) != ImageLayout.General || read == 0 ) continue;
			if ( (read & written) != 0 )
			{
				Warn?.Invoke( $"Borealis.Vulkan: a dispatch of {variant.Shader?.Name} reads and writes the same mips of '{gpu.InfoOf( texture ).Name}' (mips 0x{read & written:X}); it was skipped" );
				dispatchLayouts.Clear();
				dispatchPlan.Clear();
				sampledMasks.Clear();
				return false;
			}

			sampledMasks.Add( (texture, read) );
		}

		dispatchPlan.Clear();

		// With explicit declarations, other attributes need no bindless transitions. Otherwise infer their layout from the shader's arrays.
		if ( !declared && (variant.UsesBindlessStorageTextures || variant.ReadsBindlessTextures) )
		{
			var reached = variant.UsesBindlessStorageTextures ? ImageLayout.General : ImageLayout.ShaderRead;
			foreach ( var (_, value) in attributes.Values )
			{
				if ( value is TextureHandle texture ) dispatchLayouts.TryAdd( texture, reached );
			}
		}

		foreach ( var (texture, layout) in dispatchLayouts )
		{
			Transition( texture, layout );
			if ( layout != ImageLayout.ShaderRead ) dispatched.Add( texture );
		}

		foreach ( var (texture, mask) in sampledMasks ) MaskBarriers( texture, mask, ImageLayout.General, ImageLayout.ShaderRead );
		dispatchLayouts.Clear();
		return true;
	}

	void Plan( TextureHandle texture, ulong read, ulong written )
	{
		var (r, w) = dispatchPlan.GetValueOrDefault( texture );
		dispatchPlan[texture] = (r | read, w | written);
	}

	static ulong AllMips( int mips ) => mips >= 64 ? ulong.MaxValue : (1UL << mips) - 1;

	/// <summary>Validate the mip range and descriptor slot, warning once per binding name.</summary>
	bool Declared( string name, BindlessTexture bindless )
	{
		var info = gpu.InfoOf( bindless.Texture );
		var storage = bindless.Access == BindlessAccess.Storage;
		string problem = null;
		if ( bindless.FirstMip >= info.Mips ) problem = $"starts at mip {bindless.FirstMip} of a texture of {info.Mips}";
		else if ( bindless.MipCount > info.Mips - bindless.FirstMip ) problem = $"names {bindless.MipCount} mips from mip {bindless.FirstMip} of a texture of {info.Mips}";
		else if ( storage && bindless.MipCount > 1 ) problem = "is written in more than one mip; a storage slot holds one";
		else if ( (info.Usage & (storage ? TextureUsage.Storage : TextureUsage.Sampled)) == 0 ) problem = $"isn't a {(storage ? "storage" : "sampled")} texture, so it has no slot to read";
		else if ( SlotOf( bindless ) < 0 ) problem = $"has no {(storage ? "storage" : "sampled")} slot for mips {bindless.FirstMip}{(bindless.MipCount > 1 ? $" to {bindless.FirstMip + bindless.MipCount - 1}" : bindless.MipCount == 0 && !storage ? " on" : "")}";
		if ( problem is null ) return true;
		if ( warnedDeclarations.Add( name ) ) Warn?.Invoke( $"Borealis.Vulkan: bindless texture '{name}' ({info.Name}) {problem}; the dispatch was skipped" );
		return false;
	}

	/// <summary>Resolve the slot for the declared mip range. Keep zero-count ranges open so their views follow streamed mips.</summary>
	int SlotOf( BindlessTexture bindless )
	{
		var storage = bindless.Access == BindlessAccess.Storage;
		if ( bindless.OwnSlot ) return storage ? gpu.StorageIndex( bindless.Texture ) : gpu.BindlessIndex( bindless.Texture );

		var key = (bindless.Texture, bindless.FirstMip, storage ? 1 : bindless.MipCount, storage);
		if ( !bindlessViews.TryGetValue( key, out var view ) )
		{
			// A storage view of a cube's mip is its faces as a 2D array, as the texture's own storage view is
			var dimension = gpu.InfoOf( bindless.Texture ).Dimension;
			if ( storage ) dimension = dimension switch { TextureDimension.TextureCube or TextureDimension.TextureCubeArray => TextureDimension.Texture2DArray, _ => dimension };
			view = gpu.CreateView( bindless.Texture, new TextureViewInfo { Dimension = dimension, BaseMip = bindless.FirstMip, MipCount = storage ? 1 : bindless.MipCount }, bindless: true );
			bindlessViews[key] = view;
		}

		return storage ? gpu.StorageIndex( view ) : gpu.BindlessIndex( view );
	}

	/// <summary>The mips a dispatch sampled back in General with the rest of their textures.</summary>
	void EndDispatch()
	{
		drawer.BindlessSlots = null;
		foreach ( var (texture, mask) in sampledMasks ) MaskBarriers( texture, mask, ImageLayout.ShaderRead, ImageLayout.General );
		sampledMasks.Clear();
	}

	// Sampled mips of mixed-access textures transition to ShaderRead only for the dispatch.
	readonly Dictionary<TextureHandle, (ulong Read, ulong Written)> dispatchPlan = new();
	readonly List<(TextureHandle Texture, ulong Mask)> sampledMasks = new();

	readonly Dictionary<(TextureHandle Texture, int First, int Count, bool Storage), TextureViewHandle> bindlessViews = new();

	readonly HashSet<string> warnedDeclarations = new();

	Func<BindlessTexture, int> bindlessSlots;

	/// <summary>One barrier per run of consecutive mips in <paramref name="mask"/>.</summary>
	void MaskBarriers( TextureHandle texture, ulong mask, ImageLayout from, ImageLayout to )
	{
		for ( int mip = 0; mask >> mip != 0; mip++ )
		{
			if ( (mask >> mip & 1) == 0 ) continue;
			var count = 0;
			while ( mip + count < 64 && (mask >> (mip + count) & 1) != 0 ) count++;
			List.Barrier( MipBarrier( texture, mip, from, to, count, layerCount: 0 ) );
			mip += count;
		}
	}


	readonly Dictionary<TextureViewHandle, (TextureHandle Texture, int Mip)> viewMips = new();

	readonly Dictionary<TextureHandle, ImageLayout> dispatchLayouts = new();

	// Later draws can sample dispatch outputs by bindless index without a named texture binding.
	readonly HashSet<TextureHandle> dispatched = new();

	/// <summary>Update a buffer after prior accesses and make the new bytes visible to subsequent commands.</summary>
	public void UpdateBuffer( BufferHandle buffer, ReadOnlySpan<byte> data, long offset )
	{
		MemoryBarrier();
		List.UpdateBuffer( buffer, data, offset );
		MemoryBarrier();
	}

	/// <summary>
	/// Copy <paramref name="size"/> bytes between buffers in order with the rest of the list: after every write before it,
	/// visible to everything after it.
	/// </summary>
	public void CopyBuffer( BufferHandle source, long sourceOffset, BufferHandle destination, long destinationOffset, long size )
	{
		MemoryBarrier();
		List.CopyBuffer( source, sourceOffset, destination, destinationOffset, size );
		MemoryBarrier();
	}

	/// <summary>
	/// Fill <paramref name="size"/> bytes of a buffer from <paramref name="offset"/> (a multiple of 4) with a repeated 32-bit
	/// value, in order with the rest of the list as <see cref="CopyBuffer"/> is.
	/// </summary>
	public void FillBuffer( BufferHandle buffer, uint value, long offset, long size )
	{
		MemoryBarrier();
		List.FillBuffer( buffer, value, offset, size );
		MemoryBarrier();
	}

	/// <summary>
	/// Copy <paramref name="size"/> bytes of <paramref name="source"/> into the start of <paramref name="readback"/> (a
	/// <see cref="MemoryLocation.Readback"/> buffer) after every write before it, visible to the host once the list has finished.
	/// </summary>
	public void CopyToReadback( BufferHandle source, long offset, BufferHandle readback, long size )
	{
		MemoryBarrier();
		List.CopyBuffer( source, offset, readback, 0, size );
		List.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
	}

	/// <summary>
	/// Write timestamp <paramref name="index"/> of <paramref name="queries"/> once the work recorded so far reaches
	/// <paramref name="stage"/>, resetting <paramref name="reset"/> timestamps from it first (each is reset before it's
	/// written again).
	/// </summary>
	public void WriteTimestamp( TimestampQueries queries, int index, PipelineStage stage, int reset = 0 )
	{
		EndScope();
		if ( reset > 0 ) List.ResetTimestamps( queries, index, reset );
		List.WriteTimestamp( queries, index, stage );
	}

	/// <summary>Make every write so far visible to everything after it, keeping layouts (a UAV barrier).</summary>
	public void MemoryBarrier()
	{
		EndScope();
		List.Barrier( PipelineStage.AllCommands, MemoryAccess.MemoryWrite, PipelineStage.AllCommands, MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite );
	}

	/// <summary>Copy the viewport to a readable texture and generate mips with the requested downsample method. Resolve MSAA before copying and cap the mip count to the copied extent.</summary>
	public TextureHandle GrabFrame( int mips, ShaderFile downsample, int method, string name = null )
	{
		// A viewport outside the target still needs a defined 1x1 result.
		var info = gpu.InfoOf( Target );
		var (fromX, _, width) = CopySpan( Viewport.X, Viewport.Z, info.Width, int.MaxValue );
		var (fromY, _, height) = CopySpan( Viewport.Y, Viewport.W, info.Height, int.MaxValue );
		if ( width == 0 || height == 0 ) (width, height) = (0, 0);
		var (grabWidth, grabHeight) = (Math.Max( width, 1 ), Math.Max( height, 1 ));
		mips = Math.Clamp( mips, 1, MipChainLength( grabWidth, grabHeight ) );
		var grab = CreateTarget( grabWidth, grabHeight, info.Format, mips, name ?? "Frame grab" );

		EndScope();
		Transition( Target, ImageLayout.CopySource );
		var source = info.Samples > 1 ? ResolvedTarget( info ) : Target;
		Transition( grab, ImageLayout.CopyDestination );
		if ( width > 0 && height > 0 ) List.Blit( source, (fromX, fromY, width, height), grab, (0, 0, width, height), Filter.Nearest );
		else List.ClearTexture( grab, default );
		if ( mips > 1 ) GenerateMips( grab, downsample, method );
		Transition( grab, ImageLayout.ShaderRead );
		return grab;
	}

	/// <summary>The mips a <paramref name="width"/> by <paramref name="height"/> texture can have: down to 1x1.</summary>
	internal static int MipChainLength( int width, int height ) => System.Numerics.BitOperations.Log2( (uint)Math.Max( Math.Max( width, height ), 1 ) ) + 1;

	// These passes record serially, so they can reuse their attributes.
	ShaderAttributes passAttributes;

	ShaderAttributes PassAttributes()
	{
		passAttributes ??= new ShaderAttributes();
		passAttributes.Clear();
		return passAttributes;
	}

	static readonly string[] MipNames = ["Mip0", "Mip1", "Mip2", "Mip3", "Mip4", "Mip5", "Mip6"];

	// downsample_cs's D_DOWNSAMPLE_METHOD for the GGX kernel (Graphics.DownsampleMethod.GGX)
	const int GgxMethod = 6;

	/// <summary>
	/// Generate mips after <paramref name="initialMip"/> with one <c>downsample_cs.shader</c> dispatch per level. Stop when either dimension falls below one texel and leave the texture readable.
	/// Method 1 applies Gaussian blur and method 2 uses a transparent border.
	/// </summary>
	public void GenerateMips( TextureHandle texture, ShaderFile downsample, int method, int initialMip = 0 )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( initialMip );
		var info = gpu.InfoOf( texture );
		EndScope();
		Transition( texture, ImageLayout.General );

		var attributes = PassAttributes();
		attributes.SetCombo( "D_DOWNSAMPLE_METHOD", method );
		var next = initialMip;
		var once = info.Dimension == TextureDimension.Texture2D && info.Layers <= 1;
		var layers = LayersOf( info );
		for ( int i = initialMip; i < info.Mips - 1; i++ )
		{
			int width = info.Width >> (i + 1), height = info.Height >> (i + 1);
			if ( width < 1 || height < 1 ) break;

			// Only the first source mip may have a writer outside this dispatch chain.
			var first = i == initialMip;
			List.Barrier( new TextureBarrier
			{
				Texture = texture,
				OldLayout = ImageLayout.General,
				NewLayout = ImageLayout.ShaderRead,
				SourceStage = first ? PipelineStage.AllCommands : PipelineStage.ComputeShader,
				SourceAccess = first ? MemoryAccess.MemoryWrite : MemoryAccess.ShaderWrite,
				DestinationStage = PipelineStage.ComputeShader,
				DestinationAccess = MemoryAccess.ShaderRead,
				BaseMip = i,
				MipCount = 1,
				LayerCount = 0,
			} );
			next = i + 1;

			attributes.Set( "TextureSize", width, height );
			attributes.Set( "InvTextureSize", 1f / width, 1f / height );
			// GGX's 8x8 groups each write a 16x16 tile, so a thread stands for 2x2 texels of the mip
			int threadsX = method == GgxMethod ? (width + 1) / 2 : width, threadsY = method == GgxMethod ? (height + 1) / 2 : height;

			// The downsample reads and writes 2D mips, so a cube or array is filtered a face or slice at a time
			for ( int layer = 0; layer < layers; layer++ )
			{
				attributes.Set( "MipLevel0", View( texture, i, layer ) );
				attributes.Set( "MipLevel1", View( texture, i + 1, layer ) );
				if ( !drawer.Dispatch( List, downsample, attributes, threadsX, threadsY, 1 ) ) throw new InvalidOperationException( $"{downsample.Name} didn't dispatch" );
			}
			if ( once ) continue;

			List.Barrier( new TextureBarrier
			{
				Texture = texture,
				OldLayout = ImageLayout.ShaderRead,
				NewLayout = ImageLayout.General,
				SourceStage = PipelineStage.ComputeShader,
				SourceAccess = MemoryAccess.ShaderRead,
				DestinationStage = PipelineStage.AllCommands,
				DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
				BaseMip = i,
				MipCount = 1,
				LayerCount = 0,
			} );
		}

		if ( !once )
		{
			Transition( texture, ImageLayout.ShaderRead );
			return;
		}

		// Sampled mips are visible only to compute. Other mips still need a transition from General.
		if ( initialMip > 0 ) MipsReadable( texture, 0, initialMip, ImageLayout.General );
		MipsReadable( texture, initialMip, next - initialMip, ImageLayout.ShaderRead );
		MipsReadable( texture, next, info.Mips - next, ImageLayout.General );
		Track( texture, ImageLayout.ShaderRead );
	}

	/// <summary>
	/// <paramref name="count"/> mips from <paramref name="baseMip"/>, in <paramref name="from"/>, readable in ShaderRead by
	/// anything after what wrote them.
	/// </summary>
	void MipsReadable( TextureHandle texture, int baseMip, int count, ImageLayout from )
	{
		if ( count <= 0 ) return;
		List.Barrier( MipBarrier( texture, baseMip, from, ImageLayout.ShaderRead, count ) );
	}

	/// <summary>
	/// Fill the mips after <paramref name="initialMip"/> with <c>downsample_spd</c> (<paramref name="method"/> is
	/// <c>D_DOWNSAMPLE_METHOD</c>: box, max, min or min and max), six mips a dispatch, down to the smaller side's last
	/// texel, as <c>Graphics.GenerateMipMaps</c> does for those methods. The texture ends readable.
	/// </summary>
	public void DownsampleSpd( TextureHandle texture, ShaderFile spd, int method, int initialMip = 0 )
	{
		ArgumentOutOfRangeException.ThrowIfNegative( initialMip );
		var info = gpu.InfoOf( texture );
		EndScope();
		Transition( texture, ImageLayout.General );

		var attributes = PassAttributes();
		attributes.SetCombo( "D_DOWNSAMPLE_METHOD", method );
		attributes.SetCombo( "D_FUSED_DEPTH", 0 );
		var lastMip = Math.Min( info.Mips - 1, System.Numerics.BitOperations.Log2( (uint)Math.Min( info.Width, info.Height ) ) );
		var layers = LayersOf( info );
		for ( int source = initialMip; source < lastMip; )
		{
			int width = info.Width >> source, height = info.Height >> source;
			var mipCount = Math.Min( lastMip - source, 6 );

			// The source mip is read, the rest written; mips past the count are never written, so the last one fills them
			List.Barrier( MipBarrier( texture, source, ImageLayout.General, ImageLayout.ShaderRead, layerCount: 0 ) );
			attributes.Set( "SourceSize", width, height );
			attributes.Set( "MipCount", mipCount );

			// The downsample reads and writes 2D mips, so a cube or array is filtered a face or slice at a time
			for ( int layer = 0; layer < layers; layer++ )
			{
				attributes.Set( "Mip0", View( texture, source, layer ) );
				for ( int i = 1; i <= 6; i++ ) attributes.Set( MipNames[i], View( texture, source + Math.Min( i, mipCount ), layer ) );
				if ( !drawer.Dispatch( List, spd, attributes, (width + 63) / 64 * 256, (height + 63) / 64, 1 ) ) throw new InvalidOperationException( $"{spd.Name} didn't dispatch" );
			}

			List.Barrier( MipBarrier( texture, source, ImageLayout.ShaderRead, ImageLayout.General, layerCount: 0 ) );
			source += mipCount;
		}

		MemoryBarrier();
		Transition( texture, ImageLayout.ShaderRead );
	}

	/// <summary>
	/// Build a view's depth chain (<c>DepthChainDownsample</c>, which <c>Depth::Get</c> reads) from
	/// <paramref name="depth"/> into <paramref name="chain"/>, an RG32F storage texture of the depth's size with mips:
	/// min and max of the depth, resolved into the first mip by the first dispatch of <c>downsample_spd</c> and reduced into
	/// the rest, as Borealis's depth chain layer builds it on Source 2. Both end readable.
	/// </summary>
	public void BuildDepthChain( TextureHandle depth, TextureHandle chain, ShaderFile spd )
	{
		// Complete earlier requests while their source depth is still available.
		if ( deferredChain.Chain.IsValid && deferredChain.Chain != chain ) BuildDeferredChain();
		else deferredChain = default;

		var info = gpu.InfoOf( chain );
		EndScope();
		Transition( depth, ImageLayout.ShaderRead );
		Transition( chain, ImageLayout.General );

		var attributes = PassAttributes();
		attributes.SetCombo( "D_DOWNSAMPLE_METHOD", 5 ); // Min/max depth reduction.
														 // A multisampled depth gives its first sample, as native's depth resolve does
		attributes.SetCombo( "D_MSAA", gpu.InfoOf( depth ).Samples > 1 ? 1 : 0 );
		attributes.Set( "SourceDepth", depth );
		var fused = true;
		var lastMip = LastSpdMip( info.Width, info.Height, info.Mips );
		for ( int source = 0; source < lastMip; )
		{
			var (width, height, mipCount) = SpdBatch( info.Width, info.Height, source, lastMip );
			attributes.SetCombo( "D_FUSED_DEPTH", fused ? 1 : 0 );
			if ( fused ) attributes.Set( "Mip0Out", View( chain, source ) );
			else List.Barrier( MipBarrier( chain, source, ImageLayout.General, ImageLayout.ShaderRead ) );
			for ( int i = fused ? 1 : 0; i <= MipsPerSpdBatch; i++ ) attributes.Set( MipNames[i], View( chain, source + Math.Min( i, mipCount ) ) );
			attributes.Set( "SourceSize", width, height );
			attributes.Set( "MipCount", mipCount );
			var (x, y) = SpdDispatch( width, height );
			if ( !drawer.Dispatch( List, spd, attributes, x, y, 1 ) ) throw new InvalidOperationException( $"{spd.Name} didn't dispatch" );

			if ( !fused ) List.Barrier( MipBarrier( chain, source, ImageLayout.ShaderRead, ImageLayout.General ) );
			MemoryBarrier();
			source += mipCount;
			fused = false;
		}

		Transition( chain, ImageLayout.ShaderRead );
	}

	// downsample_spd writes at most six mip levels per workgroup. Keep the shader's dispatch contract here,
	// independent of the scene renderer's SharedPasses implementation.
	const int MipsPerSpdBatch = 6;
	static int LastSpdMip( int width, int height, int mips )
		=> Math.Min( mips - 1, System.Numerics.BitOperations.Log2( (uint)Math.Min( width, height ) ) );
	static (int Width, int Height, int Count) SpdBatch( int width, int height, int source, int lastMip )
		=> (width >> source, height >> source, Math.Min( lastMip - source, MipsPerSpdBatch ));
	static (int X, int Y) SpdDispatch( int width, int height ) => ((width + 63) / 64 * 256, (height + 63) / 64);

	/// <summary>
	/// Defer the depth chain until a draw or dispatch reads it, the source depth changes, or another chain is built.
	/// A surface binding the chain counts as a reader because its shader bindings are unknown.
	/// </summary>
	public void DeferDepthChain( TextureHandle depth, TextureHandle chain, ShaderFile spd )
	{
		if ( deferredChain.Chain.IsValid && deferredChain.Chain != chain ) BuildDeferredChain();
		deferredChain = (depth, chain, spd);
	}

	(TextureHandle Depth, TextureHandle Chain, ShaderFile Spd) deferredChain;

	/// <summary>Whether a depth chain is awaiting its first use.</summary>
	public bool DepthChainDeferred => deferredChain.Chain.IsValid;

	void BuildDeferredChain()
	{
		var (depth, chain, spd) = deferredChain;
		deferredChain = default;
		if ( chain.IsValid ) BuildDepthChain( depth, chain, spd );
	}

	/// <summary>
	/// Build the deferred chain if a draw or dispatch with <paramref name="attributes"/> reads it: its variant (<paramref name="variant"/>,
	/// else <paramref name="shader"/>'s) binds it, or with neither known (a surface's draw), the attributes hold it.
	/// </summary>
	void BuildDeferredChainFor( ShaderAttributes attributes, ShaderFile shader, ShaderVariant variant, string mode )
	{
		foreach ( var (name, value) in attributes.Values )
		{
			if ( value is not TextureHandle texture || texture != deferredChain.Chain ) continue;
			if ( (variant is not null || shader is not null) && Kind( variant ?? drawer.Variant( shader, attributes, mode ), name ) is null ) continue;
			BuildDeferredChain();
			return;
		}
	}

	static TextureBarrier MipBarrier( TextureHandle texture, int mip, ImageLayout from, ImageLayout to, int mipCount = 1, int layerCount = 1 ) => new()
	{
		Texture = texture,
		OldLayout = from,
		NewLayout = to,
		SourceStage = PipelineStage.AllCommands,
		SourceAccess = MemoryAccess.MemoryWrite,
		DestinationStage = PipelineStage.AllCommands,
		DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
		BaseMip = mip,
		MipCount = mipCount,
		LayerCount = layerCount,
	};

	void PrepareCopy( TextureHandle source, TextureHandle destination )
	{
		EndScope();
		Transition( source, ImageLayout.CopySource );
		TransitionForWrite( destination, ImageLayout.CopyDestination );
	}

	/// <summary>
	/// Copy mip <paramref name="mip"/> of <paramref name="source"/> into the same mip of <paramref name="destination"/>, the
	/// same size and format, as <c>Graphics.CopyTexture</c> does. Both are left in the copy's layouts, tracked.
	/// </summary>
	public void CopyTexture( TextureHandle source, TextureHandle destination, int mip = 0 )
	{
		// A mip copied onto itself: nothing changes
		if ( source == destination ) return;
		PrepareCopy( source, destination );
		List.CopyTexture( source, destination, mip, 1 );
	}

	/// <summary>
	/// Copy mip <paramref name="sourceMip"/>, layer <paramref name="sourceLayer"/> of <paramref name="source"/> into mip
	/// <paramref name="destinationMip"/>, layer <paramref name="destinationLayer"/> of <paramref name="destination"/>, the
	/// same size and format there, as <c>Graphics.CopyTexture</c> does between mips and slices. Both are left in the copy's
	/// layouts, tracked.
	/// </summary>
	public void CopyTexture( TextureHandle source, int sourceMip, int sourceLayer, TextureHandle destination, int destinationMip, int destinationLayer )
	{
		if ( source == destination )
		{
			CopyWithin( source, sourceMip, sourceLayer, destinationMip, destinationLayer );
			return;
		}

		PrepareCopy( source, destination );
		List.CopyTextureSubresource( source, sourceMip, sourceLayer, destination, destinationMip, destinationLayer );
	}

	/// <summary>
	/// Blit a region of <paramref name="source"/>'s mip 0 into a region of <paramref name="destination"/>'s, scaled and
	/// converted between formats. Both are left in the copy's layouts, tracked.
	/// </summary>
	public void Blit( TextureHandle source, (int X, int Y, int Width, int Height) from, TextureHandle destination, (int X, int Y, int Width, int Height) to )
	{
		if ( source == destination ) throw new ArgumentException( "A texture can't be blitted into itself" );
		PrepareCopy( source, destination );
		List.Blit( source, from, destination, to, Filter.Linear );
	}

	// One mip and layer of a texture into another of it: the whole texture ready to be written, the source's mip and layer
	// alone moved to be read for the copy and back, so the texture is left all in the tracked layout. One onto itself changes
	// nothing
	void CopyWithin( TextureHandle texture, int sourceMip, int sourceLayer, int destinationMip, int destinationLayer )
	{
		if ( sourceMip == destinationMip && sourceLayer == destinationLayer ) return;
		EndScope();
		TransitionForWrite( texture, ImageLayout.CopyDestination );
		List.Barrier( MipBarrier( texture, sourceMip, ImageLayout.CopyDestination, ImageLayout.CopySource ) with { BaseLayer = sourceLayer } );
		List.CopyTextureSubresource( texture, sourceMip, sourceLayer, texture, destinationMip, destinationLayer );
		List.Barrier( MipBarrier( texture, sourceMip, ImageLayout.CopySource, ImageLayout.CopyDestination ) with { BaseLayer = sourceLayer } );
	}

	/// <summary>
	/// Copy the viewport's part of the bound depth into <paramref name="destination"/> from its corner, as
	/// <c>Graphics.GrabDepthTexture</c> resolves the depth into a texture of its own. Both have the same format; multisampled
	/// depth into a single-sampled texture at least its size is resolved whole (sample zero, the viewport aside). False
	/// otherwise, and nothing is copied.
	/// </summary>
	public bool CopyDepth( TextureHandle destination )
	{
		if ( !Depth.IsValid ) throw new InvalidOperationException( "No depth is bound." );
		return CopyDepth( Depth, destination, Viewport );
	}

	/// <summary>
	/// As <see cref="CopyDepth(TextureHandle)"/>, from <paramref name="source"/>'s <paramref name="region"/> (x, y, width,
	/// height) rather than the bound depth's viewport: a depth that isn't bound, such as a finished frame's under what draws
	/// over its output.
	/// </summary>
	public bool CopyDepth( TextureHandle source, TextureHandle destination, Num.Vector4 region )
	{
		var from = gpu.InfoOf( source );
		var to = gpu.InfoOf( destination );
		if ( from.Format != to.Format ) return false;

		// Multisampled into one sample: resolved as a scope on the depth ends (sample zero), the whole of it
		if ( from.Samples > 1 && to.Samples <= 1 )
		{
			if ( to.Width < from.Width || to.Height < from.Height ) return false;
			EndScope();
			Transition( source, ImageLayout.DepthTarget );
			TransitionForWrite( destination, ImageLayout.DepthTarget );
			List.BeginRendering( [], new DepthTarget { Texture = source, Load = LoadOp.Load, Store = StoreOp.Store, ResolveTarget = destination } );
			List.EndRendering();
			return true;
		}

		if ( from.Samples != to.Samples ) return false;

		int x = (int)region.X, y = (int)region.Y;
		var width = Math.Min( (int)region.Z, Math.Min( from.Width - x, to.Width ) );
		var height = Math.Min( (int)region.W, Math.Min( from.Height - y, to.Height ) );
		PrepareCopy( source, destination );
		List.CopyTextureRegion( source, destination, x, y, 0, 0, width, height );
		return true;
	}

	/// <summary>
	/// A single mip of a texture as a view, made once, for binding one mip (sampled or as storage). A cube or array
	/// texture's view is a 2D array over all its layers (faces), as its own storage view is.
	/// </summary>
	public TextureViewHandle View( TextureHandle texture, int mip )
	{
		if ( mipViews.TryGetValue( (texture, mip, -1), out var view ) ) return view;
		var info = gpu.InfoOf( texture );
		var layered = info.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray or TextureDimension.Texture2DArray;
		view = gpu.CreateView( texture, layered
			? new TextureViewInfo { Dimension = TextureDimension.Texture2DArray, BaseMip = mip, MipCount = 1, LayerCount = LayersOf( info ) }
			: new TextureViewInfo { Dimension = TextureDimension.Texture2D, BaseMip = mip, MipCount = 1, LayerCount = 1 } );
		mipViews[(texture, mip, -1)] = view;
		viewMips[view] = (texture, mip);
		return view;
	}

	/// <summary>One layer (cube face, array slice) of a single mip as a 2D view, made once.</summary>
	public TextureViewHandle View( TextureHandle texture, int mip, int layer )
	{
		if ( mipViews.TryGetValue( (texture, mip, layer), out var view ) ) return view;
		view = gpu.CreateView( texture, new TextureViewInfo { Dimension = TextureDimension.Texture2D, BaseMip = mip, MipCount = 1, BaseLayer = layer, LayerCount = 1 } );
		mipViews[(texture, mip, layer)] = view;
		viewMips[view] = (texture, mip);
		return view;
	}

	/// <summary>Array layers a texture has, counting each face of a cube.</summary>
	internal static int LayersOf( in TextureInfo info )
	{
		var layers = Math.Max( info.Layers, 1 );
		return info.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray ? layers * 6 : layers;
	}

	/// <summary>
	/// Copy <paramref name="texture"/>'s mip 0 into <paramref name="readback"/> (a <see cref="MemoryLocation.Readback"/>
	/// buffer) and make it visible to the host once the list has finished.
	/// </summary>
	public void CopyToBuffer( TextureHandle texture, BufferHandle readback ) => CopyToBuffer( texture, readback, 0 );

	/// <summary>As <see cref="CopyToBuffer(TextureHandle, BufferHandle)"/>, for one mip.</summary>
	public void CopyToBuffer( TextureHandle texture, BufferHandle readback, int mip ) => CopyToBuffer( texture, readback, mip, 0 );

	/// <summary>As <see cref="CopyToBuffer(TextureHandle, BufferHandle)"/>, for one mip of one array layer.</summary>
	public void CopyToBuffer( TextureHandle texture, BufferHandle readback, int mip, int layer )
	{
		EndScope();
		Transition( texture, ImageLayout.CopySource );
		List.CopyTextureToBuffer( texture, mip, layer, readback );
		List.Barrier( new BufferBarrier { Buffer = readback, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.Host, DestinationAccess = MemoryAccess.HostRead } );
	}

	/// <summary>Close any open rendering scope; call before submitting the list.</summary>
	public void Finish() => EndScope();

	/// <summary>
	/// Copy mip 0 of <paramref name="source"/> over the whole of a swap chain image just acquired (its contents are
	/// undefined), converting the format if they differ, and leave the image ready to present. The image isn't tracked
	/// after this.
	/// </summary>
	public void CopyToPresent( TextureHandle source, TextureHandle image )
	{
		var from = gpu.InfoOf( source );
		var to = gpu.InfoOf( image );
		EndScope();
		Transition( source, ImageLayout.CopySource );
		Track( image, ImageLayout.Undefined );
		Transition( image, ImageLayout.CopyDestination );
		List.Blit( source, (0, 0, Math.Min( from.Width, to.Width ), Math.Min( from.Height, to.Height )), image, (0, 0, Math.Min( from.Width, to.Width ), Math.Min( from.Height, to.Height )), Filter.Nearest );
		Transition( image, ImageLayout.Present );
		layouts.Remove( image );
	}

	/// <summary>
	/// Copy each source's mip 0 whole into an image owned outside the device (an OpenXR swap chain's, just acquired) at its
	/// offset, raw: the formats have to be copy compatible. The image's contents are discarded first, so the sources should
	/// cover it; it's left in <paramref name="leave"/> and isn't tracked after this.
	/// </summary>
	public void CopyToExternal( TextureHandle image, ImageLayout leave, ReadOnlySpan<(TextureHandle Source, int X, int Y)> sources )
	{
		EndScope();
		foreach ( var (source, _, _) in sources ) Transition( source, ImageLayout.CopySource );
		Track( image, ImageLayout.Undefined );
		Transition( image, ImageLayout.CopyDestination );
		foreach ( var (source, x, y) in sources )
		{
			var info = gpu.InfoOf( source );
			List.CopyTextureRegion( source, image, 0, 0, x, y, info.Width, info.Height );
		}
		Transition( image, leave );
		layouts.Remove( image );
	}

	/// <summary>
	/// Close any open rendering scope and leave every texture readable, as a block's last commands: later lists can then
	/// sample what this one drew by bindless index, which no layout tracking sees.
	/// </summary>
	public void FinishReadable()
	{
		deferredChain = default;
		EndScope();
		finishing.Clear();
		finishing.AddRange( layouts.Keys );
		foreach ( var texture in finishing ) Transition( texture, ImageLayout.ShaderRead );
		finishing.Clear();
	}

	// FinishReadable's textures: Transition writes the layouts it walks, every block
	readonly List<TextureHandle> finishing = new();

	/// <summary>Destroy the textures this context created.</summary>
	public void Release()
	{
		foreach ( var view in mipViews.Values ) gpu.Destroy( view );
		foreach ( var view in bindlessViews.Values ) gpu.Destroy( view );
		bindlessViews.Clear();
		foreach ( var texture in owned ) gpu.Destroy( texture );
		if ( quadIndices.IsValid ) gpu.Destroy( quadIndices );
		if ( identityTransform.IsValid ) gpu.Destroy( identityTransform );
		mipViews.Clear();
		viewMips.Clear();
		owned.Clear();
		resolvedTarget = targetCopy = default;
		quadIndices = default;
		identityTransform = default;
		Array.Clear( readableSets );
		Array.Clear( readableVariants );
	}

	/// <summary>Gives <paramref name="attributes"/> the identity transform unless they set one, as every draw does, so drawing doesn't change a kept set.</summary>
	public void EnsureTransform( ShaderAttributes attributes )
	{
		if ( attributes.Get( TransformBufferId ) is null ) attributes.Set( TransformBufferName, IdentityTransform() );
	}

	BufferHandle identityTransform;
	const string TransformBufferName = "g_TransformBuffer";
	static readonly int TransformBufferId = AttributeIds.Of( TransformBufferName );

	/// <summary>Default transform buffer for CPU vertices: identity matrix, unit alpha and white tint.</summary>
	BufferHandle IdentityTransform()
	{
		if ( identityTransform.IsValid ) return identityTransform;
		identityTransform = gpu.CreateBuffer( new BufferInfo { Size = 64, Usage = BufferUsage.Storage } );
		gpu.WriteBuffer<uint>( identityTransform,
		[
			BitConverter.SingleToUInt32Bits( 1 ), 0, 0, 0,
			0, BitConverter.SingleToUInt32Bits( 1 ), 0, 0,
			0, 0, BitConverter.SingleToUInt32Bits( 1 ), 0,
			BitConverter.SingleToUInt32Bits( 1 ), 0xFFFFFF, 0, 0,
		] );
		return identityTransform;
	}

	/// <summary>
	/// Whether a draw's shader variant is looked up even with no depth bound, so <see cref="LastDrawUsesDepth"/> says whether it
	/// would test or write depth (for what learns which draws use depth). Off, a draw without depth looks up none.
	/// </summary>
	public bool NotesDepthUse;

	/// <summary>
	/// Whether the last draw's render state tests or writes depth, with depth bound (or <see cref="NotesDepthUse"/>); false
	/// for one without depth bound whose variant wasn't looked up.
	/// </summary>
	public bool LastDrawUsesDepth { get; private set; }

	/// <summary>
	/// Make every texture a draw samples readable, then open a scope on the target - with the bound depth/stencil when the
	/// shader tests or writes it (writable when it writes depth or stencil), read-only when it only tests; always with it when
	/// it's bound alone. Returns the depth format the draw's pipeline needs.
	/// </summary>
	Format BeginScope( ShaderFile shader, ShaderAttributes attributes, string mode )
	{
		if ( !Target.IsValid && !Depth.IsValid ) throw new InvalidOperationException( "No target is bound." );
		sampledTargets.Clear();

		var variant = Depth.IsValid || NotesDepthUse ? drawer.Variant( shader, attributes, mode ) : null;
		var uses = variant?.State is { } used && (used.DepthTest || used.DepthWrite);
		LastDrawUsesDepth = uses;
		var depth = DepthUse.None;
		if ( Depth.IsValid && variant?.State is { } state )
		{
			var stencil = depthFormat.HasStencil() && state.StencilTest;
			var writesStencil = stencil && state.StencilWriteMask != 0 && (WritesStencil( state.StencilFront ) || WritesStencil( state.StencilBack ));
			if ( state.DepthWrite || writesStencil ) depth = DepthUse.Write;
			else if ( state.DepthTest || stencil ) depth = DepthUse.ReadOnly;
		}
		return BeginScope( depth, attributes, shader, mode, Depth.IsValid ? variant : null );
	}

	static bool WritesStencil( in StencilFace face ) => face.Fail != StencilOp.Keep || face.Pass != StencilOp.Keep || face.DepthFail != StencilOp.Keep;

	/// <summary>
	/// <see cref="BeginScope(ShaderFile, ShaderAttributes, string)"/> for a surface's draw: depth as its render state uses it
	/// (written into depth alone), and a target among the attributes taken as unread, since surfaces read the view's
	/// colour and depth through the view set.
	/// </summary>
	Format BeginScope( IGeometryShader material, ShaderAttributes attributes )
	{
		if ( !Target.IsValid && !Depth.IsValid ) throw new InvalidOperationException( "No target is bound." );
		var state = material;
		LastDrawUsesDepth = state.DepthTest || state.DepthWrite;
		var depth = !Depth.IsValid ? DepthUse.None : !Target.IsValid ? DepthUse.Write : state.DepthTest || state.DepthWrite ? (state.DepthWrite ? DepthUse.Write : DepthUse.ReadOnly) : DepthUse.None;
		return BeginScope( depth, attributes, null, null, null );
	}

	// A draw samples a copy of its colour target; it can sample the depth attachment directly when it's read-only.
	Format BeginScope( DepthUse depth, ShaderAttributes attributes, ShaderFile shader, string mode, ShaderVariant variant )
	{
		if ( deferredChain.Chain.IsValid ) BuildDeferredChainFor( attributes, shader, variant, mode );
		if ( !Depth.IsValid ) depth = DepthUse.None;
		else if ( depth == DepthUse.None && !Target.IsValid ) depth = DepthUse.ReadOnly;
		if ( Depth.IsValid && depthFormat.HasStencil() )
		{
			if ( drawer.WritesStencil ) depth = DepthUse.Write;
			else if ( drawer.ReadsStencil && depth == DepthUse.None ) depth = DepthUse.ReadOnly;
		}

		if ( dispatched.Count > 0 ) ReadableAfterDispatches( attributes );

		var samplesDepth = false;
		ulong targetMips = 0, depthMips = 0, targetStorageMips = 0;
		var reflected = variant ?? (shader is null ? null : drawer.Variant( shader, attributes, mode ));
		var known = false;
		for ( int i = 0; i < ReadableKept && !known; i++ ) known = ReferenceEquals( readableSets[i], attributes ) && readableRevisions[i] == attributes.Revision && readableEpochs[i] == layoutEpoch && ReferenceEquals( readableVariants[i], reflected );
		if ( !known )
		{
			var targets = false;
			drawAccess.Clear();
			foreach ( var (name, value) in attributes.Values )
			{
				TextureHandle texture;
				TextureViewHandle view = default;
				var mip = 0;
				if ( value is TextureHandle handle ) texture = handle;
				else if ( value is TextureViewHandle mipView && viewMips.TryGetValue( mipView, out var of ) ) (texture, mip, view) = (of.Texture, of.Mip, mipView);
				else continue;

				var kind = shader is null ? null : Kind( reflected ??= drawer.Variant( shader, attributes, mode ), name );
				var storage = kind == ShaderResourceKind.StorageTexture;
				if ( texture == Target || texture == Depth )
				{
					targets = true;
					if ( kind is null ) continue;
					var attached = texture == Target || depth != DepthUse.None;

					// Only non-attachment colour mips can be written as storage during this draw.
					if ( storage && attached )
					{
						if ( texture == Target && mip > 0 && mip < 64 )
						{
							targetStorageMips |= 1UL << mip;
							continue;
						}

						throw new InvalidOperationException( $"{name} writes a target being drawn to." );
					}

					// Another mip than the one drawn to is sampled in place, in ShaderRead while the scope is open
					if ( mip > 0 && mip < 64 && attached )
					{
						if ( texture == Target ) targetMips |= 1UL << mip;
						else depthMips |= 1UL << mip;
						continue;
					}

					// Feedback from the mip being rendered requires a snapshot taken before the draw.
					if ( texture == Target )
					{
						sampledTargets.Add( (name, view) );
						continue;
					}

					if ( depth == DepthUse.Write ) throw new InvalidOperationException( $"{name} samples a target being drawn to." );
					if ( depth == DepthUse.ReadOnly )
					{
						samplesDepth = true;
						continue;
					}
				}

				// Combine aliases before choosing a layout. Whole-texture bindings sample all mips and write mip 0.
				var bits = view.IsValid ? (mip < 64 ? 1UL << mip : 0) : storage ? 1UL : ulong.MaxValue;
				ref var access = ref CollectionsMarshal.GetValueRefOrAddDefault( drawAccess, texture, out _ );
				if ( storage ) access.Written |= bits;
				else access.Sampled |= bits;
				targets |= storage;
			}

			// The target's mips: sampled and written in the same mip can't be both layouts
			if ( (targetMips & targetStorageMips) != 0 )
			{
				drawAccess.Clear();
				throw new InvalidOperationException( $"A mip of the target is both sampled and written as a storage image (mips 0x{targetMips & targetStorageMips:X})." );
			}

			ReadableForDraw();

			if ( !targets )
			{
				var slot = Array.IndexOf( readableSets, attributes );
				if ( slot < 0 ) slot = readableNext++ % ReadableKept;
				(readableSets[slot], readableRevisions[slot], readableEpochs[slot], readableVariants[slot]) = (attributes, attributes.Revision, layoutEpoch, reflected);
			}
		}

		// Preserve the binding's view type when substituting the snapshot.
		if ( sampledTargets.Count > 0 )
		{
			var whole = false;
			foreach ( var (_, view) in sampledTargets ) whole |= !view.IsValid;
			var copy = TargetCopy( whole );
			foreach ( var (name, view) in sampledTargets )
			{
				if ( view.IsValid ) attributes.Set( name, View( copy, 0 ) );
				else attributes.Set( name, copy );
			}
		}

		// Depth-test-only draws may share a writable depth scope unless they sample it. Storage writes to colour mips require a fresh scope to order consecutive writes.
		var mipsReadable = (targetMips & ~scopeTargetMips) == 0 && (depthMips & ~scopeDepthMips) == 0 && targetStorageMips == 0;
		if ( rendering && mipsReadable && (scopeDepth == depth || scopeDepth == DepthUse.Write && depth == DepthUse.ReadOnly && !samplesDepth) ) return depth == DepthUse.None ? Format.Unknown : depthFormat;
		EndScope();

		var depthTarget = default( DepthTarget );
		if ( depth != DepthUse.None )
		{
			// Loading stored depth needs a barrier even when the layout stays the same.
			var layout = depth == DepthUse.Write ? ImageLayout.DepthTarget : ImageLayout.DepthReadOnly;
			if ( depth == DepthUse.Write ) TransitionForWrite( Depth, layout );
			else Transition( Depth, layout );
			MaskBarriers( Depth, depthMips, layout, ImageLayout.ShaderRead );
			depthTarget = new DepthTarget { Texture = Depth, Layer = DepthSlice, Load = LoadOp.Load, Store = depth == DepthUse.ReadOnly ? StoreOp.None : StoreOp.Store, ReadOnly = depth == DepthUse.ReadOnly };
		}

		scopeDepthMips = depthMips;
		scopeTargetMips = targetMips;
		scopeTargetStorageMips = targetStorageMips;
		scopeMixed.AddRange( drawMixed );
		drawMixed.Clear();
		if ( Target.IsValid )
		{
			// A split scope can load colour last stored in the same layout.
			TransitionForWrite( Target, ImageLayout.ColorTarget );
			MaskBarriers( Target, targetMips, ImageLayout.ColorTarget, ImageLayout.ShaderRead );
			MaskBarriers( Target, targetStorageMips, ImageLayout.ColorTarget, ImageLayout.General );
			List.BeginRendering( [new ColorTarget { Texture = Target, Load = LoadOp.Load, Store = StoreOp.Store, Srgb = SrgbWrite }], depthTarget );
		}
		else List.BeginRendering( [], depthTarget );
		rendering = true;
		scopeDepth = depth;
		return depth == DepthUse.None ? Format.Unknown : depthFormat;
	}

	/// <summary>Transition non-attachment textures for drawing. A mixed-access texture uses General with disjoint sampled mips temporarily in ShaderRead.</summary>
	void ReadableForDraw()
	{
		foreach ( var (texture, (sampled, written)) in drawAccess )
		{
			if ( written == 0 )
			{
				if ( LayoutOf( texture ) == ImageLayout.ShaderRead ) continue;
				EndScope();
				Transition( texture, ImageLayout.ShaderRead );
				continue;
			}

			if ( (sampled & written) != 0 )
			{
				drawAccess.Clear();
				throw new InvalidOperationException( $"'{gpu.InfoOf( texture ).Name}' is both sampled and written as a storage image in the same mips." );
			}

			if ( LayoutOf( texture ) != ImageLayout.General )
			{
				EndScope();
				Transition( texture, ImageLayout.General );
			}
			else if ( storageWrites.Contains( texture ) )
			{
				EndScope();
				TransitionForWrite( texture, ImageLayout.General );
			}

			if ( sampled != 0 )
			{
				EndScope();
				MaskBarriers( texture, sampled, ImageLayout.General, ImageLayout.ShaderRead );
				drawMixed.Add( (texture, sampled) );
			}

			storageWrites.Add( texture );
		}

		drawAccess.Clear();
	}

	readonly Dictionary<TextureHandle, (ulong Sampled, ulong Written)> drawAccess = new();

	// EndScope restores the open scope's sampled mips to General.
	readonly List<(TextureHandle Texture, ulong Mask)> drawMixed = new(), scopeMixed = new();

	/// <summary>
	/// Before a draw: what dispatches wrote goes to <see cref="ImageLayout.ShaderRead"/>, as a bindless descriptor samples it,
	/// except what the draw binds itself (its attributes' textures take the layouts their bindings want).
	/// </summary>
	void ReadableAfterDispatches( ShaderAttributes attributes )
	{
		foreach ( var texture in dispatched )
		{
			if ( LayoutOf( texture ) == ImageLayout.ShaderRead ) continue;

			if ( Binds( attributes, texture ) )
			{
				storageWrites.Add( texture );
				continue;
			}

			EndScope();
			Transition( texture, ImageLayout.ShaderRead );
		}

		dispatched.Clear();
	}

	static bool Binds( ShaderAttributes attributes, TextureHandle texture )
	{
		foreach ( var (_, value) in attributes.Values )
		{
			if ( value is TextureHandle bound && bound == texture ) return true;
		}

		return false;
	}

	/// <summary>How a variant binds the texture set under <paramref name="name"/>: sampled, as a storage image, or not at all (null).</summary>
	static ShaderResourceKind? Kind( ShaderVariant variant, string name )
	{
		foreach ( var resource in variant is null ? default : variant.ResourceSpan )
		{
			if ( resource.Kind is ShaderResourceKind.Texture or ShaderResourceKind.StorageTexture && string.Equals( resource.Name, name, StringComparison.OrdinalIgnoreCase ) ) return resource.Kind;
		}

		return null;
	}

	void EndScope()
	{
		if ( !rendering ) return;
		List.EndRendering();
		rendering = false;

		// The attachments' mips sampled in place go back to their textures' tracked layouts
		if ( scopeTargetMips != 0 ) MaskBarriers( Target, scopeTargetMips, ImageLayout.ShaderRead, ImageLayout.ColorTarget );
		if ( scopeTargetStorageMips != 0 ) MaskBarriers( Target, scopeTargetStorageMips, ImageLayout.General, ImageLayout.ColorTarget );
		if ( scopeDepthMips != 0 ) MaskBarriers( Depth, scopeDepthMips, ImageLayout.ShaderRead, scopeDepth == DepthUse.Write ? ImageLayout.DepthTarget : ImageLayout.DepthReadOnly );
		scopeTargetMips = scopeDepthMips = scopeTargetStorageMips = 0;
		foreach ( var (texture, mask) in scopeMixed ) MaskBarriers( texture, mask, ImageLayout.ShaderRead, ImageLayout.General );
		scopeMixed.Clear();
	}

	/// <summary>Whether this context tracks the texture's layout.</summary>
	internal bool Tracks( TextureHandle texture ) => layouts.ContainsKey( texture );

	/// <summary>
	/// <see cref="Transition"/> for a write: one already in <paramref name="layout"/> still waits for what wrote it last, as
	/// two clears in a row must.
	/// </summary>
	void TransitionForWrite( TextureHandle texture, ImageLayout layout )
	{
		if ( deferredChain.Chain.IsValid && (texture == deferredChain.Depth || texture == deferredChain.Chain) ) BuildDeferredChain();
		if ( LayoutOf( texture ) != layout )
		{
			Transition( texture, layout );
			return;
		}

		if ( storageWrites.Count > 0 ) storageWrites.Remove( texture );
		List.Barrier( new TextureBarrier
		{
			Texture = texture,
			OldLayout = layout,
			NewLayout = layout,
			SourceStage = PipelineStage.AllCommands,
			SourceAccess = MemoryAccess.MemoryWrite,
			DestinationStage = PipelineStage.AllCommands,
			DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
			MipCount = 0,
			LayerCount = 0,
		} );
	}

	/// <summary>Move a whole texture to <paramref name="layout"/>, conservatively ordered after everything before it.</summary>
	void Transition( TextureHandle texture, ImageLayout layout )
	{
		// A deferred chain before anything uses it (a copy) or writes the depth it's built from
		if ( deferredChain.Chain.IsValid && (texture == deferredChain.Chain || texture == deferredChain.Depth && layout is ImageLayout.DepthTarget or ImageLayout.General or ImageLayout.CopyDestination) ) BuildDeferredChain();

		var from = LayoutOf( texture );
		drawer.TextureTransition( List, texture, layout, from != layout );
		if ( from == layout ) return;

		if ( storageWrites.Count > 0 ) storageWrites.Remove( texture );
		List.Barrier( new TextureBarrier
		{
			Texture = texture,
			OldLayout = from,
			NewLayout = layout,
			SourceStage = PipelineStage.AllCommands,
			SourceAccess = from == ImageLayout.Undefined ? MemoryAccess.None : MemoryAccess.MemoryWrite,
			DestinationStage = PipelineStage.AllCommands,
			DestinationAccess = MemoryAccess.MemoryRead | MemoryAccess.MemoryWrite,
			MipCount = 0,
			LayerCount = 0,
		} );
		Track( texture, layout );
	}

	/// <summary>Four bytes, red first, for a vertex colour.</summary>
	[StructLayout( LayoutKind.Sequential )]
	readonly struct Rgba( uint packed )
	{
		readonly uint packed = packed;
	}

	/// <summary>Mirrors the engine's <c>Vertex</c>, 76 bytes.</summary>
	[StructLayout( LayoutKind.Sequential )]
	readonly struct EngineVertex( Num.Vector3 position, Rgba color, Num.Vector4 uv )
	{
		readonly Num.Vector3 position = position;
		readonly Rgba color = color;
		readonly Num.Vector3 normal;
		readonly Num.Vector4 uv0 = uv;
		readonly Num.Vector4 uv1;
		readonly Num.Vector4 tangent;
	}
}
