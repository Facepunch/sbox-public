namespace Editor.SoundEditor;

internal sealed class Preview : ScenePanel
{
	private readonly SkinnedModelRenderer face;
	private readonly CameraComponent camera;
	private float elapsed;

	internal Preview()
	{
		Style.FlexGrow = 1;
		RenderScene = Scene.CreateEditorScene();
		using var scope = RenderScene.Push();

		camera = new GameObject( true, "Camera" ).AddComponent<CameraComponent>();
		camera.ZNear = 0.1f;
		camera.ZFar = 4000;
		camera.WorldRotation = new Angles( 0, 180, 0 );
		camera.FieldOfView = 10;
		camera.BackgroundColor = Color.Transparent;

		var world = RenderScene.SceneWorld;
		new ScenePointLight( world, new Vector3( 100, 100, 100 ), 500, Color.White * 4 ).ShadowsEnabled = false;
		new ScenePointLight( world, new Vector3( -100, -100, 100 ), 500, Color.White * 4 ).ShadowsEnabled = false;
		face = new GameObject( true, "Speaker" ).AddComponent<SkinnedModelRenderer>();
		face.Model = Model.Load( "models/citizen_human/human.vmdl" );
	}

	internal void UpdatePose( List<VisemeFrame> frames, float time )
	{
		using var scope = RenderScene.Push();
		RenderScene.EditorTick( elapsed += RealTime.Delta, RealTime.Delta );
		var model = face.SceneModel;
		if ( !model.IsValid() ) return;
		var eyes = model.GetAttachment( "eyes" )?.Position ?? Vector3.Zero;
		camera.WorldPosition = eyes + Vector3.Down * 0.5f + camera.WorldRotation.Backward * 120;
		model.Morphs.ResetAll();
		if ( frames.Count == 0 ) return;

		// Blend across adjacent shapes, leaving gaps silent. The runtime applies the same morph table.
		Span<float> weights = stackalloc float[LipSyncGenerator.Count];
		weights.Clear();
		float duration = 0.08f;
		for ( int i = 0; i < frames.Count; i++ )
		{
			var frame = frames[i];
			if ( (uint)frame.Viseme >= weights.Length ) continue;
			if ( time > frame.StartTime && time < frame.EndTime )
			{
				var blend = frame.EndTime - frame.StartTime;
				if ( i + 1 < frames.Count )
				{
					var next = frames[i + 1];
					var until = next.StartTime == frame.EndTime ? next.EndTime : next.StartTime;
					blend = MathF.Min( until - time, blend );
				}
				duration = MathF.Max( duration, blend );
			}
			float start = MathF.Max( 0, (frame.StartTime - time) / duration );
			float end = MathF.Min( 1, (frame.EndTime - time) / duration );
			weights[frame.Viseme] = MathF.Max( weights[frame.Viseme], end - start );
		}
		model.Morphs.ApplyVisemes( weights );
	}

	public override void OnDeleted()
	{
		RenderScene?.Destroy();
		base.OnDeleted();
	}
}
