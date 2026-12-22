using Borealis.Gpu;
using Borealis.Vulkan;
using Borealis.Shaders;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Borealis.Backend;

/// <summary>A texture's single mip, as <see cref="ShaderParameters.Set(StringToken, GpuTexture, int)"/> names one.</summary>
internal sealed record TextureMip( GpuTexture Texture, int Mip );

/// <summary>
/// Dispatch parameters take precedence over the context's attributes. A sampled mip of a texture the dispatch also
/// writes uses <see cref="ImageLayout.ShaderRead"/> only for the duration of the dispatch.
/// </summary>
internal sealed partial class BackendContext
{
	/// <summary>Each recording context owns its drawer so workers can bind independently.</summary>
	ShaderDrawer dispatchDrawer;

	/// <summary>Single-mip views made for parameterised dispatches, one a texture and mip.</summary>
	static readonly ConditionalWeakTable<BackendTexture, Dictionary<int, TextureViewHandle>> mipViews = new();

	ShaderAttributes dispatchAttributes;
	readonly HashSet<BackendTexture> dispatchWritten = new(), dispatchSampled = new();
	readonly List<(BackendTexture Texture, int Mip)> dispatchSampledMips = new();

	public override void Dispatch( GpuMaterial computeShader, ShaderParameters parameters, int x, int y, int z ) => TryDispatch( computeShader, parameters, x, y, z );

	internal override bool TryDispatch( GpuMaterial computeShader, ShaderParameters parameters, int x, int y, int z )
	{
		if ( recording is null || computeShader is not BackendMaterial { Shader: { } shader } ) return false;
		if ( shader[ShaderProgramType.Compute] is null || shader.Modes.Count == 0 ) return false;
		device.NoteUse( computeShader );
		var given = parameters as BackendParameters;

		object Value( StringToken token ) => given?.Get( token ) ?? Lookup( token );

		var drawer = dispatchDrawer ??= new ShaderDrawer( device );

		var attributes = dispatchAttributes ??= new ShaderAttributes();
		attributes.Clear();
		foreach ( var (id, token) in dispatchCombos.GetValue( shader, static s => [.. s[ShaderProgramType.Compute].DynamicCombos.Select( c => (AttributeIds.Of( c.Name ), Token( c.Name )) )] ) )
		{
			if ( (given?.GetCombo( token ) ?? LookupCombo( token )) is int value ) attributes.SetComboById( id, value );
		}

		var variant = drawer.Variant( shader, attributes );
		if ( variant?.Compute?.Bytecode is null ) return false;

		var plan = dispatchPlans.GetValue( variant, DispatchPlan.Of );
		Span<float> floats = stackalloc float[16];
		foreach ( var (token, id) in plan.Constants )
		{
			var count = Components( Value( token ), floats );
			if ( count != 0 ) SetDispatchFloats( attributes, id, floats[..count] );
		}

		CloseScope();
		var written = dispatchWritten;
		var sampled = dispatchSampled;
		var sampledMips = dispatchSampledMips;
		written.Clear();
		sampled.Clear();
		sampledMips.Clear();
		foreach ( var (index, token, id) in plan.Resources )
		{
			ref readonly var resource = ref variant.ResourceSpan[index];
			var storage = resource.Kind == ShaderResourceKind.StorageTexture;
			switch ( Value( token ) )
			{
				case TextureMip { Texture: BackendTexture texture, Mip: var mip }:
					attributes.SetById( id, MipView( texture, mip ) );
					if ( storage ) written.Add( texture );
					else sampledMips.Add( (texture, mip) );
					break;

				// The wrong shape to sample is left unset, so the dispatch reads the default of the shape it declares, as a draw does
				case BackendTexture texture when resource.Kind == ShaderResourceKind.Texture && texture.IsValid && !FitsShape( texture, resource ):
					break;

				case BackendTexture texture when resource.Kind is ShaderResourceKind.Texture or ShaderResourceKind.StorageTexture:
					attributes.SetById( id, texture.Handle );
					if ( storage ) written.Add( texture );
					else sampled.Add( texture );
					break;

				case GpuBuffer { Resource: BackendBuffer buffer }:
					attributes.SetById( id, buffer.Handle );
					break;

				case byte[] data when resource.Kind == ShaderResourceKind.ConstantBuffer:
					attributes.SetById( id, (object)data );
					break;
			}
		}

		foreach ( var texture in written ) Transition( texture, ImageLayout.General );
		foreach ( var texture in sampled ) if ( !written.Contains( texture ) ) Transition( texture, ImageLayout.ShaderRead );
		foreach ( var (texture, mip) in sampledMips )
		{
			if ( written.Contains( texture ) ) List.Barrier( MipBarrier( texture.Handle, mip, ImageLayout.General, ImageLayout.ShaderRead ) );
			else Transition( texture, ImageLayout.ShaderRead );
		}

		BindViewSet( List );
		drawer.Dispatch( List, variant, attributes, x, y, z );
		recording.Pipeline = default;
		recording.Binder = null;

		foreach ( var (texture, mip) in sampledMips )
		{
			if ( written.Contains( texture ) ) List.Barrier( MipBarrier( texture.Handle, mip, ImageLayout.ShaderRead, ImageLayout.General ) );
		}

		return true;
	}

	/// <summary>Cached parameter tokens and binding IDs for a compute variant.</summary>
	sealed class DispatchPlan
	{
		public (StringToken Token, int Id)[] Constants;
		public (int Index, StringToken Token, int Id)[] Resources;

		public static DispatchPlan Of( ShaderVariant variant )
		{
			var constants = new List<(StringToken, int)>();
			foreach ( var (variable, _) in variant.Compute.MaterialConstants )
			{
				if ( variable.Source != VariableSource.Attribute || string.IsNullOrEmpty( variable.Attribute ) ) continue;
				constants.Add( (Token( variable.Attribute ), AttributeIds.Of( variable.Attribute )) );
			}

			var resources = new List<(int, StringToken, int)>();
			var span = variant.ResourceSpan;
			for ( int i = 0; i < span.Length; i++ )
			{
				if ( span[i].Name is not { } name ) continue;
				// An append buffer's hidden counter is set under its counter's name, where the drawer looks for it
				if ( span[i].Kind == ShaderResourceKind.Counter ) name = ShaderResource.CounterName( name );
				resources.Add( (i, Token( name ), AttributeIds.Of( name )) );
			}

			return new DispatchPlan { Constants = [.. constants], Resources = [.. resources] };
		}
	}

	static readonly ConditionalWeakTable<ShaderVariant, DispatchPlan> dispatchPlans = new();
	static readonly ConditionalWeakTable<ShaderFile, (int Id, StringToken Token)[]> dispatchCombos = new();

	// Arrays for constants of more than four floats (matrices), one an attribute id, refilled each dispatch
	readonly Dictionary<int, float[]> dispatchFloats = new();

	/// <summary>
	/// ShaderAttributes owns short vectors. Longer values reuse a per-ID array owned by the recording context.
	/// </summary>
	void SetDispatchFloats( ShaderAttributes into, int id, ReadOnlySpan<float> values )
	{
		if ( values.Length <= 4 )
		{
			into.SetFloatsById( id, values );
			return;
		}

		if ( !dispatchFloats.TryGetValue( id, out var kept ) || kept.Length != values.Length ) dispatchFloats[id] = kept = new float[values.Length];
		values.CopyTo( kept );
		into.SetById( id, (object)kept );
	}

	static readonly StringToken MipLevel0 = new( "MipLevel0" ), MipLevel1 = new( "MipLevel1" ), TextureSize = new( "TextureSize" ), InvTextureSize = new( "InvTextureSize" ), DownsampleMethod = new( "D_DOWNSAMPLE_METHOD" );
	static readonly StringToken MipRegion = new( "MipRegion" );
	static readonly StringToken MaskOutput = new( "Output" ), MaskMip = new( "Mip" ), MaskSource = new( "MaskSource" ), MaskRegion = new( "MaskRegion" ), MaskCopies = new( "D_COPY" ), MaskSamples = new( "MaskSamples" );
	static readonly StringToken ResolveSource = new( "ResolveSource" ), ResolveOutput = new( "ResolveOutput" ), ResolveRegion = new( "ResolveRegion" );

	/// <summary>The frame buffer copy's mask, copy and downsample parameters, and the weighted resolve's, kept between frames.</summary>
	readonly BackendParameters maskParameters = new(), copyParameters = new(), mipParameters = new(), tailMipParameters = new(), resolveParameters = new();

	/// <summary>
	/// Resolve multisampled HDR colour from (<paramref name="x"/>, <paramref name="y"/>) into the corner of
	/// <paramref name="destination"/>'s first mip, each sample weighted by its tonemapped brightness at the view constants'
	/// exposure (<c>msaa_resolve_cs</c>; Karis): an edge resolves to about what averaging after the tonemapper gives, not to
	/// its brightest side. False, with nothing recorded, unless both are HDR colour, the source sampled and the destination
	/// storage; the caller averages instead.
	/// </summary>
	bool ResolveWeighted( BackendTexture source, BackendTexture destination, int x, int y )
	{
		if ( source is not { Samples: > 1 } || destination is null || !source.Format.IsHdrColor() || !destination.Format.IsHdrColor() ) return false;
		if ( (Gpu.InfoOf( source.Handle ).Usage & TextureUsage.Sampled) == 0 || (Gpu.InfoOf( destination.Handle ).Usage & TextureUsage.Storage) == 0 ) return false;
		if ( device.MaterialFromShader( "shaders/passes/frame/msaa_resolve_cs.shader" ) is not BackendMaterial { Shader: not null } resolve ) return false;

		int width = Math.Min( source.Width - x, destination.Width ), height = Math.Min( source.Height - y, destination.Height );
		if ( width <= 0 || height <= 0 ) return true;

		resolveParameters.Set( ResolveSource, source );
		resolveParameters.Set( ResolveOutput, destination, 0 );
		resolveParameters.Set( ResolveRegion, new Vector4( x, y, width, height ) );
		return TryDispatch( resolve, resolveParameters, width, height, 1 );
	}

	/// <summary>
	/// Combine the depth-aware mask and frame copy when the formats match. The shader resolves MSAA samples only where
	/// it copies the source.
	/// </summary>
	bool CopyFrameBufferMasked( BackendTexture source, BackendTexture copy, Rect viewport )
	{
		if ( !device.FrameBufferCopyMasked || source is null || source.Format != copy.Format ) return false;
		if ( source.Width < copy.Width || source.Height < copy.Height ) return false;
		return MaskFrameBufferCopy( copy, viewport, source );
	}

	/// <summary>
	/// Reproject the previous blurred frame where geometry is closer than the refracting surface. With a source
	/// texture, copy the remaining pixels in the readers' region.
	/// </summary>
	bool MaskFrameBufferCopy( BackendTexture copy, Rect viewport, BackendTexture source )
	{
		var shader = source is null ? "shaders/passes/frame/depthaware_mask_cs.shader" : "shaders/passes/frame/framecopy_mask_cs.shader";
		if ( device.MaterialFromShader( shader ) is not BackendMaterial { Shader: not null } mask ) return false;

		var scope = BeginGpuScope( "Frame Buffer Copy Mask" );
		var parameters = source is null ? maskParameters : copyParameters;
		parameters.Set( MaskOutput, copy, 0 );
		parameters.Set( MaskMip, copy, 1 );
		if ( source is null )
		{
			Dispatch( mask, parameters, copy.Width, copy.Height, 1 );
		}
		else
		{
			var (x0, y0, x1, y1) = ReadRegion( Math.Min( copy.Width, (int)viewport.Width ), Math.Min( copy.Height, (int)viewport.Height ) );
			parameters.Set( MaskRegion, new Vector4( x0, y0, x1, y1 ) );
			var samples = source.Samples;
			parameters.SetCombo( MaskCopies, samples switch { 1 => 1, 4 => 3, _ => 2 } );
			if ( samples > 1 ) parameters.Set( MaskSource, source );
			else parameters.Set( MaskSource, source, 0 );
			if ( samples > 1 && samples != 4 ) parameters.Set( MaskSamples, (float)samples );
			Dispatch( mask, parameters, x1 - x0, y1 - y0, 1 );
		}

		List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		EndGpuScope( scope );
		return true;
	}

	/// <summary>How far past its readers' area the copy is made: the reach of their blurred reads of its first few mips.</summary>
	const int ReadMargin = 64;

	/// <summary>How far past the copy's region each of its mips is made, in that mip's texels: its gaussian's reach into the mip above.</summary>
	const int MipMargin = 8;

	/// <summary>
	/// The pixels of a <paramref name="width"/> by <paramref name="height"/> copy its readers read (<see cref="GpuContext.FrameBufferReadArea"/>,
	/// widened by <see cref="ReadMargin"/>), or all of them (<see cref="BackendDevice.FrameBufferCopyRegions"/>).
	/// </summary>
	(int X0, int Y0, int X1, int Y1) ReadRegion( int width, int height )
	{
		var area = FrameBufferReadArea;
		if ( !device.FrameBufferCopyRegions || area.Whole || area.IsEmpty ) return (0, 0, width, height);

		// Normalized device coordinates are y up, the copy's rows down
		var x0 = (int)MathF.Floor( (area.Min.x * 0.5f + 0.5f) * width ) - ReadMargin;
		var x1 = (int)MathF.Ceiling( (area.Max.x * 0.5f + 0.5f) * width ) + ReadMargin;
		var y0 = (int)MathF.Floor( (0.5f - area.Max.y * 0.5f) * height ) - ReadMargin;
		var y1 = (int)MathF.Ceiling( (0.5f - area.Min.y * 0.5f) * height ) + ReadMargin;
		return (Math.Clamp( x0, 0, width ), Math.Clamp( y0, 0, height ), Math.Clamp( x1, 0, width ), Math.Clamp( y1, 0, height ));
	}

	/// <summary>
	/// The tiled path can limit Gaussian filtering to the readers' region plus a filter margin.
	/// The fallback filters the full viewport.
	/// </summary>
	void GenerateFrameBufferCopyMips( BackendTexture copy, Rect viewport )
	{
		if ( copy.Mips <= 1 ) return;
		var tiled = device.FrameBufferCopyTiledMips && device.MaterialFromShader( "shaders/passes/frame/framecopy_mips_cs.shader" ) is BackendMaterial { Shader: not null } tiles ? tiles : null;
		var downsample = tiled ?? device.MaterialFromShader( "shaders/passes/frame/downsample_cs.shader" ) as BackendMaterial;
		if ( downsample is not { Shader: not null } ) return;

		// Around the copy's region; downsample_cs makes a mip whole
		var (rx0, ry0, rx1, ry1) = ReadRegion( Math.Min( copy.Width, (int)viewport.Width ), Math.Min( copy.Height, (int)viewport.Height ) );
		if ( tiled is null ) (rx0, ry0, rx1, ry1) = (0, 0, (int)viewport.Width, (int)viewport.Height);

		var parameters = mipParameters;
		parameters.SetCombo( DownsampleMethod, 1 );

		var tail = tiled is not null && device.MaterialFromShader( "shaders/passes/frame/framecopy_tail_cs.shader" ) is BackendMaterial { Shader: not null } last ? last : null;
		var tailFrom = copy.Mips;
		if ( tail is not null )
		{
			tailFrom = 1;
			while ( tailFrom < copy.Mips && ((int)viewport.Width >> tailFrom > TailSize || (int)viewport.Height >> tailFrom > TailSize) ) tailFrom++;
		}

		for ( int i = 0; i < tailFrom - 1; i++ )
		{
			var width = Math.Max( 1, (int)viewport.Width >> (i + 1) );
			var height = Math.Max( 1, (int)viewport.Height >> (i + 1) );
			parameters.Set( MipLevel0, copy, i );
			parameters.Set( MipLevel1, copy, i + 1 );
			parameters.Set( TextureSize, new Vector2( width, height ) );
			parameters.Set( InvTextureSize, new Vector2( 1.0f / width, 1.0f / height ) );

			var shift = i + 1;
			var x0 = Math.Max( 0, (rx0 >> shift) - MipMargin );
			var y0 = Math.Max( 0, (ry0 >> shift) - MipMargin );
			var x1 = Math.Min( width, ((rx1 + (1 << shift) - 1) >> shift) + MipMargin );
			var y1 = Math.Min( height, ((ry1 + (1 << shift) - 1) >> shift) + MipMargin );
			if ( x1 <= x0 || y1 <= y0 ) continue;
			parameters.Set( MipRegion, new Vector4( x0, y0, x1, y1 ) );

			// A thread a texel for downsample_cs; tiled, an 8x8 group a 16x16 tile
			if ( tiled is not null ) Dispatch( downsample, parameters, (x1 - x0 + 15) / 16 * 8, (y1 - y0 + 15) / 16 * 8, 1 );
			else Dispatch( downsample, parameters, x1 - x0, y1 - y0, 1 );
			List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
		}

		if ( tailFrom >= copy.Mips ) return;

		// Mips past the last of the copy's are bound to it, unwritten
		var count = Math.Min( copy.Mips - tailFrom, TailMips.Length );
		var tailParameters = tailMipParameters;
		tailParameters.Set( MipLevel0, copy, tailFrom - 1 );
		for ( int m = 0; m < TailMips.Length; m++ ) tailParameters.Set( TailMips[m], copy, tailFrom + Math.Min( m, count - 1 ) );
		tailParameters.Set( TailInfo, new Vector4( (int)viewport.Width, (int)viewport.Height, tailFrom, count ) );
		Dispatch( tail, tailParameters, 256, 1, 1 );
		List.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.ComputeShader, MemoryAccess.ShaderRead | MemoryAccess.ShaderWrite );
	}

	/// <summary>The largest mip side <c>framecopy_tail_cs</c> makes, and its mips' attributes.</summary>
	const int TailSize = 32;
	static readonly StringToken[] TailMips = [new( "TailMip0" ), new( "TailMip1" ), new( "TailMip2" ), new( "TailMip3" ), new( "TailMip4" ), new( "TailMip5" )];
	static readonly StringToken TailInfo = new( "TailInfo" );

	/// <summary>Destroy cached mip views when the underlying image is replaced or released.</summary>
	internal static void ForgetMipViews( BackendTexture texture, Device gpu )
	{
		if ( !mipViews.TryGetValue( texture, out var views ) ) return;
		lock ( views )
		{
			foreach ( var view in views.Values ) gpu.Destroy( view );
			views.Clear();
		}
	}

	/// <summary>The texture lease owns and retires these views.</summary>
	internal static void DropMipViews( BackendTexture texture ) => mipViews.Remove( texture );

	TextureViewHandle MipView( BackendTexture texture, int mip )
	{
		var views = mipViews.GetValue( texture, static _ => new Dictionary<int, TextureViewHandle>() );
		lock ( views )
		{
			if ( views.TryGetValue( mip, out var view ) ) return view;
			// A cube or array mip is a 2D array over all its layers (faces), as the texture's own storage view is
			var info = Gpu.InfoOf( texture.Handle );
			var layered = info.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray or TextureDimension.Texture2DArray;
			view = Gpu.CreateView( texture.Handle, layered
				? new TextureViewInfo { Dimension = TextureDimension.Texture2DArray, BaseMip = mip, MipCount = 1, LayerCount = GraphicsContext.LayersOf( info ) }
				: new TextureViewInfo { Dimension = TextureDimension.Texture2D, BaseMip = mip, MipCount = 1, LayerCount = 1 } );
			views[mip] = view;
			texture.Lease?.Adopt( view );
			return view;
		}
	}
}
