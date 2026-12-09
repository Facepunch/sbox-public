using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Sandbox;

partial class PhysicsWorld3d
{
	private DebugOverlaySystem DebugOverlay => Scene?.DebugOverlay;

	/// <summary>
	/// Draws the physics debug overlays enabled through the physics_debug_draw convars into the scene's debug overlay. Call
	/// once per tick or frame.
	/// </summary>
	[EditorBrowsable( EditorBrowsableState.Never )]
	public override unsafe void DebugDraw()
	{
		if ( onDebugDrawFunctionPointer == DelegateFunctionPointer.Null )
			onDebugDrawFunctionPointer = DelegateFunctionPointer.Get<DebugDrawDelegate_t>( OnDebugDrawInternal );

		native.Draw( onDebugDrawFunctionPointer );
	}

	DelegateFunctionPointer onDebugDrawFunctionPointer;

	internal unsafe struct DebugDrawArgs
	{
		public DrawStringArgs* String;
		public DrawSegmentArgs* Segment;
		public DrawPointArgs* Point;
		public DrawBoundsArgs* Bounds;
		public DrawTransformArgs* Transform;
		public DrawShapeArgs* Shape;
	}

	internal unsafe struct DrawStringArgs
	{
		public Vector3 Position;
		public sbyte* String;
		public Color Color;
	}

	internal unsafe struct DrawSegmentArgs
	{
		public Vector3 P1;
		public Vector3 P2;
		public Color Color;
	}

	internal unsafe struct DrawPointArgs
	{
		public Vector3 Position;
		public float Size;
		public Color Color;
	}

	internal unsafe struct DrawBoundsArgs
	{
		public BBox Box;
		public Color Color;
	}

	internal unsafe struct DrawTransformArgs
	{
		public Vector3 Position;
		public Rotation Rotation;
	}

	internal enum DebugShapeType : byte { Lines, TriangleMesh, HeightField }

	/// <summary>Local-space collision geometry supplied by DrawShapeArgs_t.</summary>
	internal unsafe struct DrawShapeArgs
	{
		public Vector3* Vertices;
		public int VertexCount;
		public int* Indices;
		public int IndexCount;
		public Vector3 Position;
		public Rotation Rotation;
		public Color Color;
		public DebugShapeType Type;
	}

	[UnmanagedFunctionPointer( CallingConvention.StdCall )]
	unsafe delegate void DebugDrawDelegate_t( DebugDrawArgs* args );

	private unsafe void OnDebugDrawInternal( DebugDrawArgs* args )
	{
		if ( args == null )
			return;

		if ( args->String != null ) OnDrawStringInternal( args->String );
		else if ( args->Segment != null ) OnDrawSegmentInternal( args->Segment );
		else if ( args->Point != null ) OnDrawPointInternal( args->Point );
		else if ( args->Bounds != null ) OnDrawBoundsInternal( args->Bounds );
		else if ( args->Transform != null ) OnDrawTransformInternal( args->Transform );
		else if ( args->Shape != null ) OnDrawShapeInternal( args->Shape );
	}

	private unsafe void OnDrawShapeInternal( DrawShapeArgs* args )
	{
		if ( DebugOverlay == null )
			return;

		var vertices = new ReadOnlySpan<Vector3>( args->Vertices, args->VertexCount );
		var indices = new ReadOnlySpan<int>( args->Indices, args->IndexCount );
		var transform = new Transform( args->Position, args->Rotation );
		if ( args->Type == DebugShapeType.Lines )
			DebugOverlay.Lines( vertices, indices, args->Color, transform );
		else
			DebugOverlay.DrawCollisionMesh( vertices, indices, args->Type == DebugShapeType.TriangleMesh, args->Color, transform );
	}

	private unsafe void OnDrawStringInternal( DrawStringArgs* args )
	{
		if ( args == null )
			return;

		if ( DebugOverlay == null )
			return;

		var position = args->Position;
		var color = args->Color;
		var text = Marshal.PtrToStringAnsi( (IntPtr)args->String );
		var scope = new TextRendering.Scope( text, color, 11, "Roboto Mono", 600 ) { Outline = new TextRendering.Outline { Color = Color.Black, Size = 3, Enabled = true } };

		DebugOverlay.ScreenText( position, scope );
	}

	private unsafe void OnDrawSegmentInternal( DrawSegmentArgs* args )
	{
		if ( args == null )
			return;

		if ( DebugOverlay == null )
			return;

		var p1 = args->P1;
		var p2 = args->P2;
		var color = args->Color;

		DebugOverlay.Line( p1, p2, color );
	}

	private unsafe void OnDrawPointInternal( DrawPointArgs* args )
	{
		if ( args == null )
			return;

		if ( DebugOverlay == null )
			return;

		var position = args->Position;
		var size = args->Size;
		var color = args->Color;

		DebugOverlay.Point( position, size * 0.1f, color, overlay: true );
	}

	private unsafe void OnDrawBoundsInternal( DrawBoundsArgs* args )
	{
		if ( args == null )
			return;

		if ( DebugOverlay == null )
			return;

		var box = args->Box;
		var color = args->Color;

		DebugOverlay.Box( box, color );
	}

	private unsafe void OnDrawTransformInternal( DrawTransformArgs* args )
	{
		if ( args == null )
			return;

		if ( DebugOverlay == null )
			return;

		var position = args->Position;
		var rotation = args->Rotation;

		const float axisLength = 5.0f;

		DebugOverlay.Line( position, position + rotation.Forward * axisLength, Color.Red, overlay: true );
		DebugOverlay.Line( position, position + rotation.Right * axisLength, Color.Green, overlay: true );
		DebugOverlay.Line( position, position + rotation.Up * axisLength, Color.Blue, overlay: true );
	}
}
