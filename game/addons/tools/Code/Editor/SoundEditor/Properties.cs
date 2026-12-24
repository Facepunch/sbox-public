using Sandbox.UI.Construct;
using CompileSettings = Editor.Inspectors.SoundFileCompileSettings;

namespace Editor.SoundEditor;

internal sealed class Properties : Panel
{
	private readonly Asset asset;
	private readonly CompileSettings.Settings settings;
	private bool dirty;
	private RealTimeSince sinceEdit;

	internal Properties( Asset asset )
	{
		this.asset = asset;
		AddClass( "asset-properties" );
		settings = CompileSettings.Load( asset );
		var warning = Add.Label( "Compression is disabled. Publishing uncompressed audio can increase download size and joining time.", "asset-warning" );
		warning.Style.Display = settings.Compress ? DisplayMode.None : DisplayMode.Flex;

		var serialized = EditorTypeLibrary.GetSerializedObject( settings );
		PanelAssetEditor.AddProperties( this, serialized );
		serialized.OnPropertyChanged += _ =>
		{
			warning.Style.Display = settings.Compress ? DisplayMode.None : DisplayMode.Flex;
			dirty = true;
			sinceEdit = 0;
		};
	}

	// Coalesce slider edits, and flush immediately on save or close.
	internal void UpdateSettings()
	{
		if ( dirty && sinceEdit >= 0.2f ) Flush();
	}

	internal void Flush( bool forceCompile = false )
	{
		if ( !dirty && !forceCompile ) return;
		if ( dirty ) CompileSettings.Save( asset, settings );
		dirty = false;
		asset.Compile( forceCompile );
	}
}
