namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview
{
	private Tonemapping _tonemapping;

	private void EnsureTonemapping()
	{
		if ( _tonemapping.IsValid() || !_camera.IsValid() )
			return;

		_tonemapping = _camera.Components.GetOrCreate<Tonemapping>();

		// Editor scenes only run the enable callback on a real transition, so force one.
		_tonemapping.Enabled = false;
		_tonemapping.Enabled = true;

		ApplyTonemapping();
	}

	private void ApplyTonemapping()
	{
		if ( !_tonemapping.IsValid() )
			return;

		_tonemapping.Enabled = View.Tonemapping;
		_tonemapping.AutoExposureEnabled = View.AutoExposure;
		_tonemapping.ExposureCompensation = View.ExposureCompensation + ActiveLightRig.ExposureCompensation;
		_tonemapping.MinimumExposure = View.AutoExposure ? ActiveLightRig.MinExposure : View.Exposure;
		_tonemapping.MaximumExposure = View.AutoExposure ? ActiveLightRig.MaxExposure : View.Exposure;
	}

	private void ApplyDebugMode()
	{
		if ( _camera.IsValid() && Enum.TryParse<SceneCameraDebugMode>( View.DebugMode, out var mode ) )
			_camera.DebugMode = mode;
	}

	// Matches the scene editor, which keeps its render modes at the bottom of View Settings
	private void AddVisualizationOptions( Sandbox.UI.Menu menu )
	{
		foreach ( var entry in EditorTypeLibrary.GetEnumDescription( typeof( SceneCameraDebugMode ) ) )
		{
			var mode = (SceneCameraDebugMode)entry.ObjectValue;
			var option = menu.AddOption( entry.Title, entry.Icon, () =>
			{
				View.DebugMode = mode.ToString();
				SaveViewOptions();
				ApplyDebugMode();
			} );

			option.Checked = View.DebugMode == mode.ToString();
		}
	}

	private void AddExposureControls( Sandbox.UI.Menu menu )
	{
		AddMenuHeading( menu, "Exposure" );

		AddMenuToggle( menu, "Tonemapping", null, () => View.Tonemapping, value =>
		{
			View.Tonemapping = value;
			ApplyTonemapping();
		} );

		AddMenuToggle( menu, "Auto Exposure", null, () => View.AutoExposure, value =>
		{
			View.AutoExposure = value;
			ApplyTonemapping();
		} );

		AddMenuSlider( menu, "Compensation", -3, 3, 0.05f, View.ExposureCompensation, value =>
		{
			View.ExposureCompensation = value;
			ApplyTonemapping();
		} );

		AddMenuSlider( menu, "Fixed Exposure", 0.1f, 4, 0.05f, View.Exposure, value =>
		{
			View.Exposure = value;
			ApplyTonemapping();
		} );
	}
}
