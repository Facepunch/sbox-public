
using System.ComponentModel;

namespace Sandbox;

public static partial class Gizmo
{
	static GizmoHitbox _hitbox = new();

	/// <summary>
	/// Allows creating a gizmo hitbox which will be interactable using the mouse (or vr deck2 super controller)
	/// </summary>
	public static GizmoHitbox Hitbox => _hitbox;

	/// <summary>
	/// Contains functions to add objects to the immediate mode Scene. This
	/// is an instantiable class so it's possible to add extensions.
	/// </summary>
	public sealed partial class GizmoHitbox
	{
		internal GizmoHitbox()
		{

		}

		/// <summary>
		/// Whether or not drawn gizmos can be interacted with. Only affects gizmos in the current scope.
		/// </summary>
		public bool CanInteract
		{
			get => Active.scope.CanInteract;
			set => Active.scope.CanInteract = value;
		}

		public bool Debug { get; internal set; }

		public Ray Ray => Active.IsReportedPress ? Pressed.Ray : CurrentRay;

		public float DepthBias
		{
			get => Active.scope.HitDepthBias;
			set => Active.scope.HitDepthBias = value;
		}

		/// <summary>
		/// If this distance is closer than our previous best, this path will become the hovered path
		/// </summary>
		public void TrySetHovered( float distance )
		{
			if ( !CanInteract )
				return;
			if ( !Active.IsPicking && Pressed.Any && IsLeftMouseDown && !Active.IsReportedPress )
				return;

			distance *= DepthBias;

			var path = Active.lineScope.Enabled ? Active.lineScope.LinePath : Path;

			// we have a closer object
			if ( distance > Active.current.HitDistance )
			{
				// it's us anyway, forget it
				if ( path == Active.current.HoveredPath )
					return;

				bool currentIsParent = Active.current.HoveredPath is not null && path.StartsWith( Active.current.HoveredPath );

				if ( !currentIsParent )
					return;
			}

			Active.current.HoveredPath = path;
			Active.current.HoveredObject = Object;
			Active.current.HitDistance = distance;
			if ( !Active.IsPicking ) Active.UpdateCapture( reportedHit: true );
		}

		/// <summary>
		/// If this distance is closer than our previous best, this path will become the hovered path
		/// </summary>
		public void TrySetHovered( Vector3 position )
		{
			TrySetHovered( Camera.Position.Distance( position ) );
		}

		/// <summary>
		/// A sphere hitbox
		/// </summary>
		public void Sphere( Sphere sphere )
		{
			var recorded = Record( new( HitShapeType.Sphere, sphere.Center, Size: sphere.Radius ) );
			if ( Debug )
			{
				using var scope = PushScope();
				Sandbox.Gizmo.Draw.LineThickness = 1;
				Sandbox.Gizmo.Draw.Color = Sandbox.Gizmo.Colors.Selected.WithAlpha( 0.33f );
				Sandbox.Gizmo.Draw.LineSphere( sphere );
			}
			if ( recorded ) return;

			// convert ray to local to the sphere
			var ray = LocalRay;

			if ( !sphere.Trace( ray, float.MaxValue, out float hitDistance ) )
				return;

			// too close
			if ( hitDistance < 2.0f )
				return;

			// hit distance is in local units, use the world hit point like the other hitboxes
			TrySetHovered( Transform.PointToWorld( ray.Project( hitDistance ) ) );

			if ( Debug )
			{
				using var scope = PushScope();
				Sandbox.Gizmo.Draw.LineThickness = 1;
				Sandbox.Gizmo.Draw.Color = Sandbox.Gizmo.Colors.Selected.WithAlpha( 0.8f );
				Sandbox.Gizmo.Draw.LineSphere( sphere );
			}
		}

		/// <summary>
		/// A bounding box hitbox
		/// </summary>
		public void BBox( BBox bounds )
		{
			var recorded = Record( new( HitShapeType.Box, bounds.Mins, bounds.Maxs ) );
			if ( Debug )
			{
				using var scope = PushScope();
				Sandbox.Gizmo.Draw.LineThickness = 2;
				Sandbox.Gizmo.Draw.Color = Sandbox.Gizmo.Colors.Selected.WithAlpha( 0.33f );
				Sandbox.Gizmo.Draw.LineBBox( bounds );
			}
			if ( recorded ) return;

			// convert ray to local to the box
			var ray = LocalRay;

			if ( !bounds.Trace( ray, float.MaxValue, out float hitDistance ) )
				return;

			// hit distance is in local units, use the world hit point like the other hitboxes
			TrySetHovered( Transform.PointToWorld( ray.Project( hitDistance ) ) );

			if ( Debug )
			{
				using var scope = PushScope();

				Sandbox.Gizmo.Draw.LineThickness = 2;
				Sandbox.Gizmo.Draw.Color = Sandbox.Gizmo.Colors.Selected.WithAlpha( 0.8f );
				Sandbox.Gizmo.Draw.LineBBox( bounds );
			}
		}

		/// <summary>
		/// A 2d circle hitbox, on a plane
		/// </summary>
		public void Circle( Vector3 center, Vector3 forward, float outerRadius, float innerRadius = 0.0f )
		{
			if ( Record( new( HitShapeType.Circle, center, forward, outerRadius, innerRadius ) ) ) return;
			// convert ray to local to the box
			var ray = LocalRay;

			var plane = new Plane( center, forward );
			if ( !plane.TryTrace( ray, out var hitPoint, true ) ) return;

			var dist = Vector3.DistanceBetween( center, hitPoint );
			if ( dist > outerRadius ) return;
			if ( dist < innerRadius ) return;

			TrySetHovered( hitPoint );
		}

		/// <summary>
		/// A model hitbox
		/// </summary>
		public void Model( Model model )
		{
			if ( model is null )
				return;
			var recorded = Record( new( HitShapeType.Model, Model: model ) );

			var modelBounds = model.Bounds;

			if ( Debug )
			{
				using var scope = PushScope();
				Sandbox.Gizmo.Draw.LineThickness = 2;
				Sandbox.Gizmo.Draw.Color = Sandbox.Gizmo.Colors.Selected.WithAlpha( 0.33f );
				Sandbox.Gizmo.Draw.LineBBox( modelBounds );
			}
			if ( recorded ) return;

			// convert ray to local to the box
			var ray = LocalRay;

			if ( !modelBounds.Trace( ray, RayDepth, out _ ) )
				return;

			var hitResult = model.Trace.Ray( ray, RayDepth ).Run();
			if ( !hitResult.Hit )
				return;

			TrySetHovered( Transform.PointToWorld( hitResult.HitPosition ) );

			if ( Debug )
			{
				using var scope = PushScope();

				Sandbox.Gizmo.Draw.LineThickness = 2;
				Sandbox.Gizmo.Draw.Color = Sandbox.Gizmo.Colors.Selected.WithAlpha( 0.8f );
				Sandbox.Gizmo.Draw.LineBBox( modelBounds );
			}
		}

		/// <summary>
		/// A 2d sprite hitbox
		/// </summary>
		public void Sprite( Vector3 center, float size, bool worldspace = true ) => Sprite( center, new Vector2( size ), worldspace );

		/// <summary>
		/// A 2d sprite hitbox with its own width and height
		/// </summary>
		internal void Sprite( Vector3 center, Vector2 size, bool worldspace )
		{
			if ( Record( new( HitShapeType.Sprite, center, size, WorldSpace: worldspace ) ) ) return;
			var position = Transform.Position + center;
			var halfSize = size * 0.5f;
			var plane = new Plane( position, Camera.Rotation.Forward );
			var hit = plane.TryTrace( CurrentRay, out var hitPoint, true );

			if ( hit )
			{
				if ( worldspace )
				{
					var toHitPoint = hitPoint - position;
					hit = Math.Abs( Vector3.Dot( toHitPoint, Camera.Rotation.Right ) ) <= halfSize.x &&
						  Math.Abs( Vector3.Dot( toHitPoint, Camera.Rotation.Up ) ) <= halfSize.y;
				}
				else
				{
					var hitScreenPos = Camera.ToScreen( hitPoint );
					var centerScreenPos = Camera.ToScreen( position );
					hit = Math.Abs( hitScreenPos.x - centerScreenPos.x ) <= halfSize.x &&
						  Math.Abs( hitScreenPos.y - centerScreenPos.y ) <= halfSize.y;
				}
			}

			if ( Debug )
			{
				using var scope = PushScope();

				Draw.Color = Colors.Selected.WithAlpha( hit ? 0.8f : 0.33f );
				Draw.Sprite( center, size, Texture.White, false );
			}

			if ( !hit )
				return;

			TrySetHovered( hitPoint );
		}

		// PAINDAY
		[EditorBrowsable( EditorBrowsableState.Never ), Obsolete( "maxDistance is obsolete and unused" )]
		public void Model( Model model, float maxDistance = 10000 )
		{
			Model( model );
		}
	}
}
