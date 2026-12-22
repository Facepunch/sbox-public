using Editor.Wizards;

namespace Editor.Inspectors;

/// <summary>
/// The asset inspector's publishing button: checked while the asset publishes, and a menu to turn it on or off, publish,
/// open its settings or its page.
/// </summary>
static class AssetPublishMenu
{
	/// <summary>The toolbar option for <paramref name="asset"/>, or null when it can't be published again (a download).</summary>
	public static Option Create( Asset asset )
	{
		if ( AssetSystem.IsCloudInstalled( asset.Package ) && string.IsNullOrWhiteSpace( asset.GetSourceFile( true ) ) )
			return null;

		var option = new Option( "Publishing", "cloud_upload" );
		option.Checkable = true;
		option.FetchCheckedState = () => asset.Publishing.Enabled;
		option.Triggered = () => Open( asset );
		return option;
	}

	static void Open( Asset asset )
	{
		var context = asset.Publishing.BuildPublishContext();
		var menu = new ContextMenu();

		if ( !context.PublishingEnabled )
		{
			menu.AddOption( $"Can't publish: {context.ReasonForDisabling}", "block" ).Enabled = false;
		}
		else if ( !asset.Publishing.Enabled )
		{
			menu.AddOption( "Enable Publishing", "cloud_upload", () => SetEnabled( asset, true ) );
		}
		else
		{
			menu.AddOption( "Publish...", "upload", () => PublishWizard.Open( asset.Publishing.CreateTemporaryProject(), asset.Publishing.BuildPublishContext() ) );
			menu.AddOption( "Publishing Settings", "settings", () => ProjectSettingsWindow.OpenForProject( asset.Publishing.CreateTemporaryProject() ) );
			menu.AddOption( "Open on Web", "launch", () => _ = OpenWeb( asset ) );
			menu.AddSeparator();
			menu.AddOption( "Disable Publishing", "cloud_off", () => SetEnabled( asset, false ) );
		}

		menu.OpenAtCursor();
	}

	static void SetEnabled( Asset asset, bool enabled )
	{
		asset.Publishing.Enabled = enabled;
		asset.Publishing.Save();
	}

	static async Task OpenWeb( Asset asset )
	{
		var project = asset.Publishing.CreateTemporaryProject();
		var package = await Package.FetchAsync( project.Config.FullIdent, false );
		if ( package is null )
		{
			Log.Warning( $"{project.Config.FullIdent} isn't published yet" );
			return;
		}

		EditorUtility.OpenFolder( project.ViewUrl );
	}
}
