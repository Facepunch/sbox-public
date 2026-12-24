namespace Sandbox;

/// <summary>
/// A local volume on the overlay root. Disabling that root removes all overrides together.
/// </summary>
internal sealed class PhotoEffects
{
	readonly DepthOfField _depth;
	readonly MotionBlur _motion;
	readonly ColorAdjustments _color;
	readonly Tonemapping _exposure;
	CameraComponent.AutoExposureSetup _previousExposure;

	internal PhotoEffects( GameObject root )
	{
		var volume = root.AddComponent<PostProcessVolume>();
		volume.SceneVolume = new Volumes.SceneVolume { Type = Volumes.SceneVolume.VolumeTypes.Infinite };
		volume.Priority = int.MaxValue;

		_depth = root.AddComponent<DepthOfField>( false );
		_depth.FrontBlur = _depth.BackBlur = true;
		_depth.FocusRange = 500;
		_motion = root.AddComponent<MotionBlur>( false );
		_color = root.AddComponent<ColorAdjustments>( false );
		_exposure = root.AddComponent<Tonemapping>( false );
	}

	internal void Apply( CameraComponent camera, PhotoLensSettings lens, PhotoImageSettings image )
	{
		_depth.BlurSize = lens.BlurSize;
		_depth.FocalDistance = lens.Distance.MeterToInch();
		_depth.BladeCount = lens.Blades;
		_depth.Enabled = lens.Enabled;

		_motion.Scale = image.MotionBlur;
		_motion.Enabled = _motion.Scale > 0;

		_color.Saturation = image.Saturation;
		_color.Contrast = image.Contrast;
		_color.Brightness = image.Brightness;
		_color.Enabled = image.Saturation != 1 || image.Contrast != 1 || image.Brightness != 1;

		ApplyExposure( camera, image );
	}

	void ApplyExposure( CameraComponent camera, PhotoImageSettings image )
	{
		if ( !image.Exposure )
		{
			RestoreExposure( camera );
			return;
		}

		// Tonemapping writes directly to the camera. Manual exposure fixes the luminance
		// multiplier at one and applies compensation in stops after the clamp.
		if ( _previousExposure is null )
		{
			_previousExposure = new();
			CopyExposure( camera.AutoExposure, _previousExposure );
		}

		_exposure.MinimumExposure = image.AutoExposure ? MathF.Min( image.Minimum, image.Maximum ) : 1;
		_exposure.MaximumExposure = image.AutoExposure ? MathF.Max( image.Minimum, image.Maximum ) : 1;
		_exposure.ExposureCompensation = image.Compensation;
		_exposure.Rate = image.AutoExposure ? 1 : 0;
		_exposure.Enabled = true;
	}

	internal void RestoreExposure( CameraComponent camera )
	{
		if ( _previousExposure is null ) return;

		if ( _exposure.IsValid() )
			_exposure.Enabled = false;

		if ( camera.IsValid() )
			CopyExposure( _previousExposure, camera.AutoExposure );

		_previousExposure = null;
	}

	static void CopyExposure( CameraComponent.AutoExposureSetup from, CameraComponent.AutoExposureSetup to )
	{
		to.Enabled = from.Enabled;
		to.MinimumExposure = from.MinimumExposure;
		to.MaximumExposure = from.MaximumExposure;
		to.Compensation = from.Compensation;
		to.Rate = from.Rate;
	}
}
