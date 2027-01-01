using System.ComponentModel;

namespace Sandbox;

partial class PhysicsWorldInternal
{
	[ConVar( "physics_debug_draw", ConVarFlags.Cheat, Help = "Draw physics shapes." )]
	internal static int DebugDrawShapes { get; set; }

	[ConVar( "physics_debug_draw_mass", ConVarFlags.Cheat, Help = "Draw the mass and center of mass of physics bodies." )]
	internal static int DebugDrawMass { get; set; }

	[ConVar( "physics_debug_draw_contacts", ConVarFlags.Cheat, Help = "Draw physics contacts." )]
	internal static int DebugDrawContacts { get; set; }

	[ConVar( "physics_debug_draw_joints", ConVarFlags.Cheat, Help = "Draw physics joints." )]
	internal static int DebugDrawJoints { get; set; }

	[ConVar( "physics_debug_draw_bounds", ConVarFlags.Cheat, Help = "Draw the bounds of physics shapes." )]
	internal static int DebugDrawBoundsMode { get; set; }

	internal Scene Scene { get; set; }

	/// <summary>
	/// A SceneWorld where debug SceneObjects exist.
	/// </summary>
	[EditorBrowsable( EditorBrowsableState.Never )]
	public virtual SceneWorld DebugSceneWorld { get; set; }

	/// <summary>
	/// Draws the physics debug overlays enabled via the physics_debug_draw convars into the scene's debug overlay.
	/// Call once per tick or frame.
	/// </summary>
	[EditorBrowsable( EditorBrowsableState.Never )]
	public virtual void DebugDraw() { }

	internal enum DebugShapeType : byte { Lines, TriangleMesh, HeightField }

	private protected void DrawDebugShape( ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices, DebugShapeType type, Transform transform, Color color )
	{
		if ( type == DebugShapeType.Lines )
			Scene?.DebugOverlay?.Lines( vertices, indices, color, transform );
		else
			Scene?.DebugOverlay?.DrawCollisionMesh( vertices, indices, type == DebugShapeType.TriangleMesh, color, transform );
	}

	private protected void DrawDebugString( Vector3 position, string text, Color color )
	{
		var scope = new TextRendering.Scope( text, color, 11, "Roboto Mono", 600 ) { Outline = new TextRendering.Outline { Color = Color.Black, Size = 3, Enabled = true } };
		Scene?.DebugOverlay?.ScreenText( position, scope );
	}

	private protected void DrawDebugSegment( Vector3 from, Vector3 to, Color color ) => Scene?.DebugOverlay?.Line( from, to, color );

	private protected void DrawDebugPoint( Vector3 position, float size, Color color ) => Scene?.DebugOverlay?.Point( position, size * 0.1f, color, overlay: true );

	private protected void DrawDebugBounds( BBox bounds, Color color ) => Scene?.DebugOverlay?.Box( bounds, color );

	private protected void DrawDebugTransform( Vector3 position, Rotation rotation )
	{
		if ( Scene?.DebugOverlay is not { } overlay ) return;

		const float axisLength = 5.0f;
		overlay.Line( position, position + rotation.Forward * axisLength, Color.Red, overlay: true );
		overlay.Line( position, position + rotation.Right * axisLength, Color.Green, overlay: true );
		overlay.Line( position, position + rotation.Up * axisLength, Color.Blue, overlay: true );
	}
}
