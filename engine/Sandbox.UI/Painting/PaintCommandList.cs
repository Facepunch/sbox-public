using System.Threading;
using System.Runtime.CompilerServices;

namespace Sandbox.Rendering;

/// <summary>
/// Records drawing for a painter or panel without requiring a scene renderer.
/// </summary>
public abstract partial class PaintCommandList
{
	public abstract bool Enabled { get; set; }
	public abstract PaintAttributes Attributes { get; }
	public abstract void Reset();
	public abstract void Clear( Color color, bool clearColor = true, bool clearDepth = true, bool clearStencil = true );
	public abstract void DrawQuad( Rect rect, Material material, Color color );
	internal abstract void PushRenderTarget();
	internal abstract void PopRenderTarget();
	public abstract void SetRenderTarget( RenderTargetHandle target );
	public abstract void ReleaseRenderTarget( RenderTargetHandle target );
	internal abstract RenderTargetHandle GetRenderTarget( string name, int width, int height, ImageFormat colorFormat, ImageFormat depthFormat, MultisampleAmount msaa, int numMips, bool engineOwned );
	public abstract void InsertList( PaintCommandList list );
	internal abstract PaintAttributes BeginDrawAttributes();
	internal abstract void DrawQuad( Rect rect, Material material, Color color, PaintAttributes attributes );
	internal abstract void DrawIndexedInstanced( GpuBuffer indices, Material material, int count, PaintAttributes attributes );
	internal abstract void DrawText( TextRendering.TextBlock block, Rect rect, TextFlag flags, float angleDegrees = 0 );
	internal abstract void GenerateMipMaps( RenderTargetHandle target, PaintMipmapFilter filter );
	internal abstract void AddAction( Action action );
	internal abstract void Execute();
	internal abstract void ExecuteOnRenderThread();
	internal abstract Lock SyncRoot { get; }
	internal abstract int GetCheckpoint();
	internal abstract void Rewind( int checkpoint );
	internal abstract T FindResource<T>() where T : class, IResource;
	internal abstract void RegisterResource( IResource resource );

	internal interface IResource
	{
		void Reset();
		void BeginExecute();
	}

	internal void DisposePainter()
	{
		Reset();
		FindResource<Painter.Context>()?.Batcher.Dispose();
	}
}

/// <summary>Attributes recorded for a painter's draws.</summary>
public abstract class PaintAttributes
{
	public abstract void Set( StringToken token, float value );
	public void Set( StringToken token, double value ) => Set( token, (float)value );
	public abstract void Set( StringToken token, SamplerState sampler );
	public abstract void Set( StringToken token, RenderTargetHandle.DepthTextureRef texture, int mip = -1 );
	public abstract void Set( StringToken token, RenderTargetHandle.ColorIndexRef texture );
	public abstract void Set( StringToken token, RenderTargetHandle.SizeHandle size, bool inverse = false );
	public abstract void Set( StringToken token, int value );
	public abstract void Set( StringToken token, bool value );
	public abstract void Set( StringToken token, Vector2 value );
	public abstract void Set( StringToken token, Vector3 value );
	public abstract void Set( StringToken token, Vector4 value );
	public abstract void Set( StringToken token, Matrix value );
	public abstract void Set( StringToken token, GpuBuffer value );
	public abstract void Set( StringToken token, Texture texture, int mip = -1 );
	public abstract void Set( StringToken token, RenderTargetHandle.ColorTextureRef texture, int mip = -1 );
	public abstract void SetCombo( StringToken token, int value );
	public void SetCombo( StringToken token, bool value )
		=> SetCombo( token, value ? 1 : 0 );

	public void SetCombo<T>( StringToken token, T t ) where T : unmanaged, Enum
	{
		var intValue = Unsafe.SizeOf<T>() switch
		{
			1 => Unsafe.As<T, byte>( ref t ),
			2 => (int)Unsafe.As<T, short>( ref t ),
			8 => (int)Unsafe.As<T, long>( ref t ),
			_ => Unsafe.As<T, int>( ref t )
		};
		SetCombo( token, intValue );
	}

	public RenderTargetHandle GrabFrameTexture( string token, PaintMipmapFilter filter = PaintMipmapFilter.None, int maxMips = 0 ) => GrabFrameTexture( token, filter, maxMips, out _ );
	internal abstract RenderTargetHandle GrabFrameTexture( string token, PaintMipmapFilter filter, int maxMips, out int entry, bool engineOwned = false );
	internal abstract void RaiseGrabFrameTextureMips( int entry, int mips );
}

public enum PaintMipmapFilter
{
	Box,
	GaussianBlur,
	GaussianBorder,
	Max,
	Min,
	MinMax,
	GGX,
	Default = 0,
	None = -1
}
