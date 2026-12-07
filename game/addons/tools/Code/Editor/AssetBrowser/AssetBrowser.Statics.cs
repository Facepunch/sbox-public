using System.IO;

namespace Editor;

public partial class AssetBrowser
{
	/// <summary>
	/// Copies or moves a dropped file, skipping it if the destination is already occupied.
	/// </summary>
	internal static void DropFile( string source, string destination, DropAction action )
	{
		if ( System.IO.Path.GetFullPath( source ) == System.IO.Path.GetFullPath( destination ) )
			return;

		try
		{
			if ( action == DropAction.Copy )
				File.Copy( source, destination );
			else
				File.Move( source, destination );
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException && System.IO.Path.Exists( destination ) )
		{
			Log.Warning( $"Couldn't drop '{source}' onto '{destination}': {e.Message}" );
		}
	}

	/// <summary>
	/// Gets the closest open <see cref="Project"/> to the current focused widget
	/// </summary>
	public static WrappedAssetBrowser Get()
	{
		WrappedAssetBrowser browser;

		// 1. try to find one for the current focused window
		if ( Application.FocusWidget is { } focused )
		{
			var manager = focused.GetWindow() is DockWindow dockable
				? dockable.DockManager
				: EditorWindow?.DockManager;

			browser = manager?.FindDockWidget( focused )?.Widget as WrappedAssetBrowser;
			if ( browser.IsValid() ) return browser;
		}

		// 2. try the primary instance
		browser = MainAssetBrowser.Instance;
		if ( browser.IsValid() ) return browser;

		return null;
	}

	/// <summary>
	/// Gets the closest open <see cref="Project"/> to the current focused widget, or creates a new one
	/// </summary>
	private static WrappedAssetBrowser GetOrCreate()
	{
		if ( Get() is { } browser )
			return browser;

		EditorWindow.DockManager.SetDockState( "Asset Browser", true );
		return MainAssetBrowser.Instance;
	}

	/// <summary>
	/// Opens an AssetBrowser to the <paramref name="asset"/>, raising the window into view.
	/// Clears any active search filter so the asset isn't hidden.
	/// If no AssetBrowser is open already, a new one will be opened. 
	/// </summary>
	public static void OpenTo( Asset asset, bool skipEvents = false )
	{
		var wrapped = GetOrCreate();
		if ( wrapped is null ) return;

		EditorWindow.DockManager.RaiseDock( wrapped );

		var browser = wrapped.GetBrowser( asset );
		wrapped.SwitchTo( browser );
		browser.Focus( true );
		browser.Search.Clear();
		browser.FocusOnAsset( asset, skipEvents );
	}

	/// <summary>
	/// Opens an AssetBrowser to the <paramref name="entry"/> location, raising the window into view.
	/// If no AssetBrowser is open already, a new one will be opened. 
	/// </summary>
	public static void OpenTo( AssetEntry entry, bool skipEvents = false )
	{
		if ( entry.Asset is { } asset )
		{
			OpenTo( asset, skipEvents );
			return;
		}

		var wrapped = GetOrCreate();
		if ( wrapped is null ) return;

		EditorWindow.DockManager.RaiseDock( wrapped );

		var browser = wrapped.GetBrowser( entry );
		wrapped.SwitchTo( browser );
		browser.Focus( true );
		browser.Search.Clear();
		browser.NavigateTo( entry.AbsolutePath );
	}
}
