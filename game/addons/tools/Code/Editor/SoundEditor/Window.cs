using UI = Sandbox.UI;

namespace Editor.SoundEditor;

public sealed class Window : PanelAssetEditor, AssetSystem.IEventListener
{
	private readonly Timeline timeline;
	private readonly Properties properties;
	private readonly Preview preview;
	private readonly UI.Button generate, subtitles;
	private readonly Asset asset;
	private readonly SoundFile sound;
	private int revision;

	[EditorForAssetType( "vsnd" )]
	public static void OpenAsset( Asset asset ) => new Window( asset ).ShowEditor();

	private Window( Asset asset ) : base( $"Sound Editor - {asset.Name}", "volume_up", new( 1100, 800 ) )
	{
		Host.MinSize = new( 900, 640 );
		this.asset = asset;
		TrackAsset( asset );
		sound = SoundFile.Load( asset.Path );

		var file = Menus.AddMenu( "File" );
		file.AddOption( "Save", "save", Save ).Shortcut = "Ctrl+S";
		file.AddOption( "Full Recompile", "refresh", Recompile );
		file.AddSeparator();
		file.AddOption( "Open Asset Location", "folder", () => EditorUtility.OpenFolder( asset.AbsolutePath ) );
		file.AddSeparator();
		file.AddOption( "Close Window", "close", Host.RequestClose ).Shortcut = "Ctrl+Q";

		Tools.AddButton( "", "save", Save ).Tooltip = "Save lip sync and subtitles (Ctrl+S)";
		Tools.AddSeparator();
		generate = Tools.AddButton( "Generate Lip Sync", "record_voice_over", GenerateLipSync );
		generate.Tooltip = "Replace the viseme track with mouth shapes generated from this sound.";
		subtitles = Tools.AddButton( "Set Subtitles...", "subtitles", () => timeline.EditTranscript() );
		subtitles.Tooltip = "Enter a transcript and distribute words along the speech.";
		Tools.AddSpacer();
		Tools.AddButton( "", "refresh", Recompile ).Tooltip = "Recompile the sound from source";

		timeline = new Timeline( asset );
		preview = new Preview();
		properties = new Properties( asset );
		AddDock( "Preview", "face", preview );
		AddDock( "Properties", "edit", properties, DockPosition.Right, 0.32f );
		AddDock( "Timeline", "timeline", timeline, DockPosition.Bottom, 0.32f, "Preview" );
		Status.AddLeft( new UI.Label( "Space to play or pause. Drag edges to retime. Right-click to add words and visemes." ) );
		ReloadSound();
	}

	public override void AssetOpen( Asset other )
	{
		if ( other == asset ) Host.Focus();
		else OpenAsset( other );
	}

	void AssetSystem.IEventListener.OnAssetChanged( Asset changed )
	{
		if ( changed == asset ) ReloadSound();
	}

	private async void ReloadSound()
	{
		var request = ++revision;
		generate.Disabled = subtitles.Disabled = true;
		try
		{
			if ( !sound.IsValid() || !await sound.LoadAsync() )
			{
				if ( request == revision ) Status.ShowMessage( "Unable to load the sound." );
				return;
			}

			if ( request != revision ) return;
			var samples = await sound.GetSamplesAsync();
			if ( request != revision ) return;
			timeline.SetSamples( samples, sound.Duration, sound.ResourcePath );
			generate.Disabled = samples is not { Length: > 0 };
			subtitles.Disabled = sound.Duration <= 0;
		}
		catch ( Exception e )
		{
			if ( request == revision ) Status.ShowMessage( e.Message );
		}
	}

	private void GenerateLipSync()
	{
		if ( !generate.Disabled )
			timeline.SetVisemes( LipSyncGenerator.Generate( timeline.Samples, timeline.Duration ) );
	}

	private void Recompile()
	{
		timeline.Save( asset );
		properties.Flush( forceCompile: true );
	}

	private void Save()
	{
		properties.Flush();
		timeline.Save( asset );
	}

	public override void Tick()
	{
		base.Tick();
		properties.UpdateSettings();
		timeline.UpdatePlayback();
		if ( preview.IsVisible ) preview.UpdatePose( timeline.Frames, timeline.Time );
	}

	public override void OnButtonTyped( ButtonEvent e )
	{
		if ( e.StopPropagation ) return;
		if ( e.HasCtrl && e.Button == "s" ) Save();
		else if ( e.HasCtrl && e.Button == "q" ) Host.RequestClose();
		else if ( e.Button == "space" ) timeline.Play( e.HasCtrl );
		else { base.OnButtonTyped( e ); return; }
		e.StopPropagation = true;
	}

	public override void OnDeleted()
	{
		revision++;
		timeline.Stop();
		Save();
		base.OnDeleted();
	}
}
