namespace Sandbox.Menu;

/// <summary>
/// Attached at runtime to the Flatgrass warehouse wall buttons so clicking one
/// (or flinging a prop into it) toggles gravity in the Sandbox menu scene.
/// </summary>
public sealed class MenuWarehouseButton : Component, Component.ITriggerListener
{
	public SandboxMenuScene MenuScene { get; set; }

	private PointLight _indicatorLight;
	private ModelRenderer _modelRenderer;
	private SkinnedModelRenderer _skinnedRenderer;
	private Vector3 _restLocalPos;
	private float _pressAnim;
	private TimeSince _sincePressed = 10f;

	public void Initialize( SandboxMenuScene menuScene )
	{
		MenuScene = menuScene;
		_restLocalPos = LocalPosition;
		_modelRenderer = GameObject.GetComponent<ModelRenderer>();
		_skinnedRenderer = GameObject.GetComponent<SkinnedModelRenderer>();

		GameObject.Tags.Add( "menubutton" );

		// Larger invisible trigger sphere makes clicking from the menu camera forgiving while letting props pass cleanly.
		var triggerObj = new GameObject( true, "ButtonHitTrigger" );
		triggerObj.Parent = GameObject;
		triggerObj.Flags = GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		triggerObj.Tags.Add( "menubutton" );
		triggerObj.LocalPosition = Vector3.Up * 6f;

		var sphere = triggerObj.AddComponent<SphereCollider>();
		sphere.Radius = 24f;
		sphere.IsTrigger = true;

		var lightObj = new GameObject( true, "ButtonLight" );
		lightObj.Parent = GameObject;
		lightObj.Flags = GameObjectFlags.NotSaved | GameObjectFlags.NotNetworked;
		lightObj.LocalPosition = Vector3.Up * 12f;

		_indicatorLight = lightObj.AddComponent<PointLight>();
		_indicatorLight.Radius = 110f;
		_indicatorLight.Shadows = false;

		UpdateVisualState();
	}

	public void Press()
	{
		if ( _sincePressed < 0.25f || !MenuScene.IsValid() )
			return;

		_sincePressed = 0f;
		_pressAnim = 1f;

		MenuScene.ToggleGravity();
		Sound.Play( "sounds/ui/ui.select.sound" );
		UpdateVisualState();
	}


	protected override void OnUpdate()
	{
		if ( _pressAnim > 0f )
		{
			_pressAnim = MathF.Max( 0f, _pressAnim - Time.Delta * 5f );
			LocalPosition = _restLocalPos - LocalRotation.Up * (_pressAnim * 2.5f);
		}
		else if ( LocalPosition != _restLocalPos )
		{
			LocalPosition = _restLocalPos;
		}

		UpdateVisualState();
	}

	private void UpdateVisualState()
	{
		var zeroG = MenuScene?.ZeroGravity ?? true;
		var lightColor = zeroG ? new Color( 0.22f, 0.82f, 1.0f ) : new Color( 1.0f, 0.28f, 0.12f );
		var tint = zeroG ? new Color( 0.85f, 0.96f, 1.0f ) : new Color( 1.0f, 0.72f, 0.65f );

		if ( _indicatorLight.IsValid() )
			_indicatorLight.LightColor = lightColor;

		if ( _modelRenderer.IsValid() )
			_modelRenderer.Tint = tint;

		if ( _skinnedRenderer.IsValid() )
			_skinnedRenderer.Tint = tint;
	}

	void ITriggerListener.OnTriggerEnter( Collider other )
	{
		if ( _sincePressed < 0.75f )
			return;

		var prop = other.GameObject.GetComponentInParent<MenuFloatingProp>();
		if ( !prop.IsValid() || !prop.Body.IsValid() || prop.Body.Velocity.Length <= 120f )
			return;

		Press();
	}
}
