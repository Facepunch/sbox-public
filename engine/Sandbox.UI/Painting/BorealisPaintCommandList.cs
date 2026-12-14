using Borealis.Vulkan;
using System.Threading;
using Num = System.Numerics;

namespace Sandbox.Rendering;

/// <summary>Panel drawing recorded directly for the scene-independent Borealis device.</summary>
internal sealed class BorealisPaintCommandList : PaintCommandList
{
	readonly DrawingDevice device;
	static int nextId;
	readonly string targetPrefix = $"paint-{Interlocked.Increment( ref nextId )}/";
	readonly List<Entry> entries = new();
	readonly List<IResource> resources = new();
	readonly Dictionary<string, Texture> targets = new();
	readonly Stack<(TextureHandle Target, TextureHandle Depth, Num.Vector4 Viewport)> targetStack = new();
	readonly Access attributes, drawAttributes;
	readonly RenderAttributes draw = RenderAttributes.CreateManaged();
	internal override Lock SyncRoot { get; } = new();
	public override bool Enabled { get; set; } = true;
	public override PaintAttributes Attributes => attributes;

	enum Operation { Action, List, BeginDraw, Quad, Indexed, Text, Clear, Push, Pop, Target, MakeTarget, Release, Mips, Grab, Float, Int, Bool, Vector2, Vector3, Vector4, Matrix, Buffer, Texture, TargetTexture, TargetIndex, TargetSize, Sampler, Combo }
	struct Entry
	{
		internal Operation Op;
		internal object Object;
		internal Material Material;
		internal Access Access;
		internal StringToken Token;
		internal string Name;
		internal Vector4 Data;
		internal Matrix Matrix;
		internal Rect Rect;
		internal Color Color;
		internal int Count, Mips;
	}

	internal BorealisPaintCommandList( DrawingDevice device )
	{
		this.device = device;
		attributes = new Access( this, false );
		drawAttributes = new Access( this, true );
	}
	void Add( Entry entry ) { lock ( SyncRoot ) entries.Add( entry ); }
	internal override int GetCheckpoint() => entries.Count;
	internal override void Rewind( int checkpoint ) { lock ( SyncRoot ) entries.RemoveRange( checkpoint, entries.Count - checkpoint ); }
	internal override T FindResource<T>() => resources.OfType<T>().FirstOrDefault();
	internal override void RegisterResource( IResource resource ) => resources.Add( resource );
	public override void Reset()
	{
		lock ( SyncRoot )
		{
			entries.Clear();
			foreach ( var resource in resources ) resource.Reset();
			foreach ( var (name, texture) in targets ) device.ReturnTarget( targetPrefix + name, texture );
			targets.Clear();
		}
	}
	public override void Clear( Color color, bool clearColor = true, bool clearDepth = true, bool clearStencil = true )
		=> Add( new() { Op = Operation.Clear, Color = color, Count = (clearColor ? 1 : 0) | (clearDepth ? 2 : 0) } );
	public override void DrawQuad( Rect rect, Material material, Color color ) => DrawQuad( rect, material, color, attributes );
	internal override void DrawQuad( Rect rect, Material material, Color color, PaintAttributes attributes )
		=> Add( new() { Op = Operation.Quad, Rect = rect, Material = material, Color = color, Access = (Access)attributes } );
	internal override void DrawIndexedInstanced( GpuBuffer indices, Material material, int count, PaintAttributes attributes )
		=> Add( new() { Op = Operation.Indexed, Object = indices, Material = material, Count = count, Access = (Access)attributes } );
	internal override void DrawText( TextRendering.TextBlock block, Rect rect, TextFlag flags, float angleDegrees = 0 )
		=> Add( new() { Op = Operation.Text, Object = block, Rect = rect, Count = (int)flags, Data = new Vector4( angleDegrees, 0, 0, 0 ) } );
	internal override void AddAction( Action action ) => Add( new() { Op = Operation.Action, Object = action } );
	public override void InsertList( PaintCommandList list ) => Add( new() { Op = Operation.List, Object = list } );
	internal override PaintAttributes BeginDrawAttributes() { Add( new() { Op = Operation.BeginDraw } ); return drawAttributes; }
	internal override void PushRenderTarget() => Add( new() { Op = Operation.Push } );
	internal override void PopRenderTarget() => Add( new() { Op = Operation.Pop } );
	public override void SetRenderTarget( RenderTargetHandle target ) => Add( new() { Op = Operation.Target, Name = target.Name } );
	public override void ReleaseRenderTarget( RenderTargetHandle target ) => Add( new() { Op = Operation.Release, Name = target.Name } );
	internal override RenderTargetHandle GetRenderTarget( string name, int width, int height, ImageFormat colorFormat, ImageFormat depthFormat, MultisampleAmount msaa, int numMips, bool engineOwned )
	{
		if ( depthFormat != ImageFormat.None || msaa != MultisampleAmount.MultisampleNone ) throw new NotSupportedException( "Panel painting uses single-sample colour targets." );
		Add( new() { Op = Operation.MakeTarget, Name = name, Data = new Vector4( width, height, 0, 0 ), Count = (int)colorFormat, Mips = numMips } );
		return new() { Name = name };
	}
	internal override void GenerateMipMaps( RenderTargetHandle target, PaintMipmapFilter filter ) => Add( new() { Op = Operation.Mips, Name = target.Name, Count = (int)filter } );
	Texture MakeTarget( string name, int width, int height, ImageFormat format, int mips )
	{
		mips = Math.Clamp( mips, 1, 1 + (int)Math.Log2( Math.Max( 1, Math.Min( width, height ) ) ) );
		if ( targets.TryGetValue( name, out var target ) && target.Width == width && target.Height == height && target.ImageFormat == format && target.Mips == mips ) return target;
		if ( target is not null ) device.ReturnTarget( targetPrefix + name, target );
		return targets[name] = device.RentTarget( targetPrefix + name, width, height, format, mips );
	}
	void Mips( Texture texture, int method )
	{
		if ( texture.Mips > 1 ) device.Context.GenerateMips( device.TextureOf( texture ), device.Shader( "shaders/passes/frame/downsample_cs.shader" ), method );
	}
	internal override void ExecuteOnRenderThread() => Execute();
	internal override void Execute()
	{
		if ( !Enabled ) return;
		lock ( SyncRoot )
		{
			foreach ( var resource in resources ) resource.BeginExecute();
			foreach ( var entry in entries ) Play( entry );
		}
	}
	void Play( in Entry e )
	{
		var context = device.Context;
		var attr = e.Access?.Draw == true ? draw : device.Attributes;
		switch ( e.Op )
		{
			case Operation.Action: ((Action)e.Object)(); break;
			case Operation.List: ((PaintCommandList)e.Object).Execute(); break;
			case Operation.BeginDraw: draw.Clear(); device.Attributes.MergeTo( draw ); break;
			case Operation.Clear:
				if ( (e.Count & 1) != 0 ) context.Clear( new Num.Vector4( e.Color.r, e.Color.g, e.Color.b, e.Color.a ) );
				if ( (e.Count & 2) != 0 && context.Depth.IsValid ) context.ClearDepth();
				break;
			case Operation.Quad: device.DrawQuad( e.Rect, e.Material, e.Color, attr ); break;
			case Operation.Indexed: device.DrawIndexed( (GpuBuffer)e.Object, e.Material, e.Count, attr ); break;
			case Operation.Text:
				var text = (TextRendering.TextBlock)e.Object;
				if ( text.IsEmpty ) break;
				GpuFontText.Bind( device.Attributes, text.Upload() );
				device.DrawQuad( e.Rect.Align( text.Size, (TextFlag)e.Count ).Floor(), Material.UI.Text, Color.White, device.Attributes, e.Data.x );
				break;
			case Operation.Push: targetStack.Push( (context.Target, context.Depth, context.Viewport) ); break;
			case Operation.Pop:
				var previous = targetStack.Pop(); context.SetTarget( previous.Target, previous.Depth ); context.Viewport = previous.Viewport; break;
			case Operation.MakeTarget: MakeTarget( e.Name, (int)e.Data.x, (int)e.Data.y, (ImageFormat)e.Count, e.Mips ); break;
			case Operation.Target: device.Target( targets[e.Name] ); break;
			case Operation.Release: if ( targets.Remove( e.Name, out var released ) ) device.ReturnTarget( targetPrefix + e.Name, released ); break;
			case Operation.Mips: Mips( targets[e.Name], e.Count ); break;
			case Operation.Grab:
				var size = context.Viewport;
				var maxMips = 1 + (int)MathF.Log2( Math.Max( size.Z, size.W ) );
				var sourceFormat = device.Gpu.InfoOf( context.Target ).Format;
				var grabFormat = sourceFormat == Format.RGBA16Float ? ImageFormat.RGBA16161616F : sourceFormat == Format.RGBA32Float ? ImageFormat.RGBA32323232F : ImageFormat.RGBA8888;
				var grabbed = MakeTarget( e.Name, (int)size.Z, (int)size.W, grabFormat, e.Count < 0 ? 1 : Math.Min( e.Mips > 0 ? e.Mips : maxMips, maxMips ) );
				context.CopyTarget( device.TextureOf( grabbed ) );
				if ( e.Count >= 0 ) Mips( grabbed, e.Count );
				attr.Set( "UIFrameGrabEncoded", grabFormat is ImageFormat.RGBA16161616F or ImageFormat.RGBA32323232F && attr.GetBool( "UIGammaOutput" ) );
				attr.Set( e.Token, grabbed ); break;
			case Operation.Float: attr.Set( e.Token, e.Data.x ); break;
			case Operation.Int: attr.Set( e.Token, e.Count ); break;
			case Operation.Bool: attr.Set( e.Token, e.Count != 0 ); break;
			case Operation.Vector2: attr.Set( e.Token, new Vector2( e.Data.x, e.Data.y ) ); break;
			case Operation.Vector3: attr.Set( e.Token, new Vector3( e.Data.x, e.Data.y, e.Data.z ) ); break;
			case Operation.Vector4: attr.Set( e.Token, e.Data ); break;
			case Operation.Matrix: attr.Set( e.Token, e.Matrix ); break;
			case Operation.Buffer: attr.Set( e.Token, (GpuBuffer)e.Object ); break;
			case Operation.Texture: attr.Set( e.Token, (Texture)e.Object, e.Count ); break;
			case Operation.TargetTexture: attr.Set( e.Token, targets[e.Name], e.Count ); break;
			case Operation.TargetIndex: attr.Set( e.Token, targets[e.Name].Index ); break;
			case Operation.TargetSize:
				var dimensions = e.Name is null ? new Vector2( context.Viewport.Z, context.Viewport.W ) : new Vector2( targets[e.Name].Width, targets[e.Name].Height );
				dimensions /= Math.Max( e.Mips, 1 );
				attr.Set( e.Token, e.Count != 0 ? new Vector2( 1 / dimensions.x, 1 / dimensions.y ) : dimensions ); break;
			case Operation.Sampler: attr.Set( e.Token, (SamplerState)e.Object ); break;
			case Operation.Combo: attr.SetCombo( e.Token, e.Count ); break;
		}
	}

	sealed class Access( BorealisPaintCommandList list, bool draw ) : PaintAttributes
	{
		internal bool Draw => draw;
		void Set( Entry entry ) { entry.Access = this; list.Add( entry ); }
		public override void Set( StringToken token, float value ) => Set( new() { Op = Operation.Float, Token = token, Data = new Vector4( value, 0, 0, 0 ) } );
		public override void Set( StringToken token, int value ) => Set( new() { Op = Operation.Int, Token = token, Count = value } );
		public override void Set( StringToken token, bool value ) => Set( new() { Op = Operation.Bool, Token = token, Count = value ? 1 : 0 } );
		public override void Set( StringToken token, Vector2 value ) => Set( new() { Op = Operation.Vector2, Token = token, Data = new Vector4( value.x, value.y, 0, 0 ) } );
		public override void Set( StringToken token, Vector3 value ) => Set( new() { Op = Operation.Vector3, Token = token, Data = new Vector4( value.x, value.y, value.z, 0 ) } );
		public override void Set( StringToken token, Vector4 value ) => Set( new() { Op = Operation.Vector4, Token = token, Data = value } );
		public override void Set( StringToken token, Matrix value ) => Set( new() { Op = Operation.Matrix, Token = token, Matrix = value } );
		public override void Set( StringToken token, GpuBuffer value ) => Set( new() { Op = Operation.Buffer, Token = token, Object = value } );
		public override void Set( StringToken token, Texture texture, int mip = -1 ) => Set( new() { Op = Operation.Texture, Token = token, Object = texture, Count = mip } );
		public override void Set( StringToken token, SamplerState sampler ) => Set( new() { Op = Operation.Sampler, Token = token, Object = sampler } );
		public override void SetCombo( StringToken token, int value ) => Set( new() { Op = Operation.Combo, Token = token, Count = value } );
		public override void Set( StringToken token, RenderTargetHandle.ColorTextureRef texture, int mip = -1 ) => Set( new() { Op = Operation.TargetTexture, Token = token, Name = texture.Name, Count = mip } );
		public override void Set( StringToken token, RenderTargetHandle.DepthTextureRef texture, int mip = -1 ) => throw new NotSupportedException( "Panel painting doesn't use depth textures." );
		public override void Set( StringToken token, RenderTargetHandle.ColorIndexRef texture ) => Set( new() { Op = Operation.TargetIndex, Token = token, Name = texture.Name } );
		public override void Set( StringToken token, RenderTargetHandle.SizeHandle size, bool inverse = false ) => Set( new() { Op = Operation.TargetSize, Token = token, Name = size.IsViewport ? null : size.Name, Mips = size.Divisor, Count = inverse ? 1 : 0 } );
		internal override RenderTargetHandle GrabFrameTexture( string token, PaintMipmapFilter filter, int maxMips, out int entry, bool engineOwned = false )
		{
			entry = list.entries.Count;
			var name = token;
			Set( new() { Op = Operation.Grab, Token = token, Name = name, Count = (int)filter, Mips = maxMips } );
			return new() { Name = name };
		}
		internal override void RaiseGrabFrameTextureMips( int entry, int mips )
		{
			var grab = list.entries[entry]; grab.Mips = Math.Max( grab.Mips, mips ); list.entries[entry] = grab;
		}
	}
}
