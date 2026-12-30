namespace Editor;

public sealed class PointLightTool : LightRadiusTool<PointLight>
{
	protected override float GetRadius( PointLight light ) => light.Radius;
	protected override void SetRadius( PointLight light, float radius ) => light.Radius = radius;
}

public sealed class SpotLightTool : LightRadiusTool<SpotLight>
{
	protected override float GetRadius( SpotLight light ) => light.Radius;
	protected override void SetRadius( SpotLight light, float radius ) => light.Radius = radius;
}

public sealed class AreaLightTool : LightRadiusTool<AreaLight>
{
	protected override float GetRadius( AreaLight light ) => light.Radius;
	protected override void SetRadius( AreaLight light, float radius ) => light.Radius = radius;
}

public abstract class LightRadiusTool<T> : EditorTool<T> where T : Light
{
	IDisposable _undo;

	protected abstract float GetRadius( T light );
	protected abstract void SetRadius( T light, float radius );

	public override void OnDisabled()
	{
		_undo?.Dispose();
		_undo = null;
	}

	public override void OnUpdate()
	{
		var light = GetSelectedComponent<T>();
		if ( !Gizmo.Pressed.Any || !light.IsValid() )
		{
			_undo?.Dispose();
			_undo = null;
		}
		if ( !light.IsValid() ) return;

		using var scope = Gizmo.Scope( "Light Radius", light.WorldTransform.WithScale( 1 ) );
		if ( Gizmo.Control.UpdateSphere( "Radius", GetRadius( light ), out var radius ) )
		{
			_undo ??= SceneEditorSession.Active.UndoScope( "Change Light Radius" ).WithComponentChanges( light ).Push();
			SetRadius( light, MathF.Max( radius, 0 ) );
		}
		Gizmo.Draw.Sphere( "Radius", GetRadius( light ), light.LightColor );
	}
}
