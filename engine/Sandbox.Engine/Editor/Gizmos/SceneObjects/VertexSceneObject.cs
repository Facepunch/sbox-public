using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

/// <summary>A reusable gizmo batch with retained GPU geometry.</summary>
internal sealed class VertexSceneObject : SceneCustomObject
{
	internal readonly record struct RenderState( Graphics.PrimitiveType Type, Material Material, Texture Texture,
		bool IgnoreDepth, bool CullBackfaces, float LineThickness, Color Color );

	public List<Vertex> Vertices { get; } = new();
	public RenderState State { get; set; }
	public Graphics.PrimitiveType PrimitiveType => State.Type;
	RenderState _appliedState;
	Vertex[] _uploaded = [];
	internal int UploadCount { get; private set; }
	internal int LastUsedFrame { get; set; }
	bool _visible = true;

	/// <summary>
	/// What a frame draws of the batch. While a frame handed over may be drawing on the render thread
	/// (<see cref="Rendering.RenderSync.Overlapping"/>), the first <see cref="Write"/> since that hand-over keeps this for that
	/// frame and goes on in the other, as <see cref="SceneDynamicObject"/> does: the frame draws the buffer, count, material and
	/// primitive type it was handed over with, not the next frame's.
	/// </summary>
	sealed class Drawn
	{
		public GpuBuffer<Vertex> Buffer;
		public int Count;
		public Material Material;
		public Graphics.PrimitiveType Type;

		public void CopyFrom( Drawn other ) => (Buffer, Count, Material, Type) = (other.Buffer, other.Count, other.Material, other.Type);
	}

	Drawn _drawn = new(), _drawnHeld;
	long _splitEpoch = -1, _splitPublished = -1;

	/// <summary>What <see cref="Write"/> writes: split from what a frame handed over draws at its first write since the hand-over.</summary>
	Drawn ForWriting()
	{
		if ( !Rendering.RenderSync.Overlapping ) return _drawn;
		var epoch = Rendering.RenderSync.Epoch;
		if ( _splitEpoch == epoch || Rendering.RenderSync.OnRenderThread ) return _drawn;
		_splitEpoch = epoch;

		// The other set isn't drawn in this frame. Written in this order for ForDrawing, which reads them in the other order
		var held = _drawn;
		var fresh = _drawnHeld ?? new Drawn();
		fresh.CopyFrom( held );
		Volatile.Write( ref _drawnHeld, held );
		Volatile.Write( ref _splitPublished, epoch );
		Volatile.Write( ref _drawn, fresh );
		return fresh;
	}

	/// <summary>What a draw on this thread reads: on the render thread, its frame's as it was handed over.</summary>
	Drawn ForDrawing()
	{
		var current = Volatile.Read( ref _drawn );
		if ( !Rendering.RenderSync.OnRenderThread ) return current;
		return Volatile.Read( ref _splitPublished ) == Rendering.RenderSync.Epoch ? Volatile.Read( ref _drawnHeld ) : current;
	}

	public VertexSceneObject( SceneWorld world ) : base( world )
	{
		Bounds = BBox.FromPositionAndSize( 0, float.MaxValue );
		Batchable = false;
	}

	public void Write()
	{
		var vertices = CollectionsMarshal.AsSpan( Vertices );
		SetVisible( !vertices.IsEmpty );
		var drawn = ForWriting();
		if ( vertices.IsEmpty || !Graphics.IsAvailable )
		{
			drawn.Count = 0;
			Vertices.Clear();
			return;
		}

		var recreate = !drawn.Buffer.IsValid() || drawn.Buffer.ElementCount < vertices.Length;
		var changed = recreate || drawn.Count != vertices.Length
			|| !MemoryMarshal.AsBytes( vertices ).SequenceEqual( MemoryMarshal.AsBytes( _uploaded.AsSpan( 0, vertices.Length ) ) );
		if ( recreate )
		{
			// A frame handed over that draws the old buffer keeps it until it's drawn
			drawn.Buffer?.Dispose();
			var capacity = checked(vertices.Length + Math.Min( vertices.Length / 4, 1024 ));
			drawn.Buffer = new GpuBuffer<Vertex>( capacity, GpuBuffer.UsageFlags.Vertex );
			_uploaded = new Vertex[capacity];
		}
		if ( changed )
		{
			vertices.CopyTo( _uploaded );
			// The device writes it after the frame drawing on the render thread, if one is
			drawn.Buffer.SetData( vertices );
			UploadCount++;
		}

		if ( recreate || _appliedState != State )
		{
			ColorTint = State.Color;
			RenderLayer = State.IgnoreDepth ? SceneRenderLayer.OverlayWithoutDepth : SceneRenderLayer.OverlayWithDepth;
			var opaque = !State.IgnoreDepth && State.Type != Graphics.PrimitiveType.Points;
			Flags.IsOpaque = opaque;
			Flags.IsTranslucent = !opaque;
			Flags.CastShadows = false;
			Attributes.Set( "LineThickness", State.LineThickness );
			Attributes.Set( "TextureColor", State.Texture ?? Texture.White );
			Attributes.SetCombo( "D_NO_ZTEST", State.IgnoreDepth ? 1 : 0 );
			Attributes.SetCombo( "D_NO_CULLING", State.CullBackfaces ? 0 : 1 );
			Attributes.SetCombo( "D_SNAP_TO_SCREEN_PIXELS", 0 );
			Attributes.SetCombo( "D_SHADED", 0 );
			Attributes.SetCombo( "D_DEPTH_BIAS", 1 );
			_appliedState = State;
		}
		drawn.Count = vertices.Length;
		drawn.Material = State.Material;
		drawn.Type = State.Type;
		Vertices.Clear();
	}

	internal void SetVisible( bool visible )
	{
		if ( _visible == visible ) return;
		_visible = visible;
		RenderingEnabled = visible;
	}

	public override void RenderSceneObject()
	{
		var drawn = ForDrawing();
		if ( drawn.Count > 0 && drawn.Buffer.IsValid() )
			Graphics.Draw( drawn.Buffer, drawn.Material, vertexCount: drawn.Count, attributes: Attributes, primitiveType: drawn.Type );
	}
}
