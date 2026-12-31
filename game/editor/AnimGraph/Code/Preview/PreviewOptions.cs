using Sandbox.UI;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

/// <summary>
/// The visualization options a preview offers. Only what a tool can actually show - a clip
/// preview has no graph to name active animations from.
/// </summary>
[Flags]
internal enum PreviewOption
{
	None = 0,
	Bones = 1,
	Ground = 2,
	RootMotion = 4,
	FocusBone = 8,
	Camera = 16,

	/// <summary>Everything a plain model preview can show.</summary>
	All = Bones | Ground | RootMotion | FocusBone | Camera
}

/// <summary>
/// The display and camera controls shared by every 3D preview - what to draw over the model,
/// where to point the camera, how wide a lens to use. Each tool remembers its own settings, so
/// turning bones on in the skeleton editor doesn't turn them on in the graph.
/// </summary>
internal sealed class PreviewOptions
{
	private readonly ModelViewport _preview;
	private readonly string _tool;
	private readonly PreviewOption _options;
	private readonly List<(string Title, string Icon, Func<bool> Get, Action<bool> Set)> _extra = [];

	public Action<Panel> CameraSettings { get; set; }
	public UI.Button FocusPicker { get; private set; }

	public PreviewOptions( ModelViewport preview, string tool, PreviewOption options = PreviewOption.All, bool bonesByDefault = false )
	{
		_preview = preview;
		_tool = tool;
		_options = options;

		preview.Options = this;

		if ( Has( PreviewOption.Bones ) )
			preview.ShowBones = Cookie( "bones", bonesByDefault );

		if ( Has( PreviewOption.Ground ) )
			preview.ShowGround = Cookie( "ground", true );

		if ( Has( PreviewOption.RootMotion ) )
			preview.ShowRootMotion = Cookie( "rootmotion", false );

		if ( Has( PreviewOption.Camera ) )
			preview.FieldOfView = Cookie( "fov", 60f );
	}

	private bool Has( PreviewOption option ) => _options.HasFlag( option );

	public T Cookie<T>( string key, T fallback ) => EditorCookie.Get( $"animgraph.preview.{_tool}.{key}", fallback );
	public void SetCookie<T>( string key, T value ) => EditorCookie.Set( $"animgraph.preview.{_tool}.{key}", value );

	/// <summary>
	/// Add an option of the tool's own to the display menu, like the graph's active animations.
	/// </summary>
	public void AddDisplayOption( string title, string icon, Func<bool> getValue, Action<bool> setValue )
	{
		_extra.Add( (title, icon, getValue, setValue) );
	}

	public void Build()
	{
		var bar = _preview.Toolbar;
		var display = new UI.Menu();
		display.AboutToShow += menu =>
		{
			menu.Clear();
			if ( Has( PreviewOption.RootMotion ) )
				AddOption( menu, "Root Motion Velocity", "north_east", _preview.ShowRootMotion, value => SetCookie( "rootmotion", _preview.ShowRootMotion = value ) );
			foreach ( var option in _extra )
				AddOption( menu, option.Title, option.Icon, option.Get(), option.Set );
			if ( Has( PreviewOption.Bones ) )
				AddOption( menu, "Bones", "device_hub", _preview.ShowBones, value => SetCookie( "bones", _preview.ShowBones = value ) );
			if ( Has( PreviewOption.Ground ) )
				AddOption( menu, "Ground", "grid_4x4", _preview.ShowGround, value => SetCookie( "ground", _preview.ShowGround = value ) );
		};

		bar.AddMenu( "", "visibility", display ).Tooltip = "Preview display options";
		bar.AddSpacer();
		if ( Has( PreviewOption.FocusBone ) )
		{
			FocusPicker = bar.AddButton( "", "my_location", PickBone );
			RefreshFocusBone();
		}

		bar.AddButton( "", "center_focus_strong", _preview.FrameCamera ).Tooltip = "Frame model";
		if ( Has( PreviewOption.Camera ) )
		{
			UI.Button camera = null;
			camera = bar.AddButton( "", "video_settings", () => OpenCameraSettings( camera ) );
			camera.Tooltip = "Camera settings";
		}
	}

	private static void AddOption( UI.Menu menu, string text, string icon, bool value, Action<bool> changed )
	{
		var option = menu.AddOption( text, changed );
		option.Icon = icon;
		option.Checked = value;
		option.StaysOpen = true;
	}

	private void PickBone()
	{
		var bones = _preview.PreviewModel is { } model
			? BoneMaskWeights.GetBones( model )
			: BoneMaskWeights.GetBones( _preview.PreviewSkeleton );
		BonePicker.Open( FocusPicker, bones, _preview.FocusBone, _preview.SetFocusBone );
	}

	public void RefreshFocusBone()
	{
		if ( FocusPicker is null ) return;
		FocusPicker.Active = !string.IsNullOrEmpty( _preview.FocusBone );
		FocusPicker.Tooltip = FocusPicker.Active ? $"Focus on {_preview.FocusBone}" : "Focus camera on a bone";
	}

	private void OpenCameraSettings( Panel button )
	{
		if ( CameraSettings is not null )
		{
			CameraSettings( button );
			return;
		}

		var settings = new CameraSettings { FieldOfView = _preview.FieldOfView };
		var so = settings.GetSerialized();
		so.OnPropertyChanged += property => SetCookie( "fov", _preview.FieldOfView = property.GetValue<float>() );

		OpenSettingsPopup( button, so );
	}

	/// <summary>
	/// The popup camera settings are edited in, so a preview with its own settings object still
	/// gets the same panel.
	/// </summary>
	public static void OpenSettingsPopup( Panel button, SerializedObject settings )
	{
		var popup = new AnimationPopup( button, 360 );
		popup.Style.Padding = 8;
		popup.AddChild( new UI.ControlSheet { Target = settings.ToList() } ).Style.FlexGrow = 1;
	}
}

internal class CameraSettings
{
	[Range( 10f, 90f ), Step( 1f )]
	public float FieldOfView { get; set; } = 60f;
}
