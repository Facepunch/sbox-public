using System.IO;
using Sandbox.UI;
using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.AnimGraph;

public partial class Window : AssetSystem.IEventListener
{
	private Panel _notice;

	void AssetSystem.IEventListener.OnAssetChanged( Asset asset )
	{
		if ( asset == _asset && !Saving && asset.HasSourceFile )
			CheckExternalChanges();
	}

	private void ClearNotice()
	{
		_notice?.Delete( true );
		_notice = null;
	}

	// Keep a conflict with its document, even if it arrives in a background tab.
	private bool CheckExternalChanges()
	{
		try
		{
			if ( !_session.HasExternalChanges() )
			{
				ClearNotice();
				return false;
			}
		}
		catch ( Exception e ) when ( e is IOException or UnauthorizedAccessException )
		{
			Log.Warning( e, $"AnimGraph: could not check external changes to {GraphPath}" );
			return false;
		}

		if ( _notice != null ) return true;
		_notice = Add.Panel( "graph-notice" );
		_notice.Add.Label( $"{_asset.Name} changed on disk. Reload discards local edits." );
		_notice.AddChild( new UI.Button( "Reload", "sync", "primarybutton", Reload ) );
		_notice.AddChild( new UI.Button( "Overwrite", "save", "flatbutton", Overwrite ) );
		_notice.AddChild( new UI.Button( "Save As...", "save_as", "flatbutton", () => _editor.Save( true ) ) );
		return true;
	}

	private void Reload()
	{
		try { OpenSession( Session.Load( _asset ) ); }
		catch ( Exception e ) { Log.Warning( e, $"AnimGraph: failed to reload {GraphPath}" ); }
	}

	private void Overwrite()
	{
		if ( Saving ) return;
		Saving = true;
		try { Save( FilePath, overwriteChanges: true ); }
		catch ( Exception e ) { Log.Error( e, $"AnimGraph: failed to overwrite {GraphPath}" ); }
		finally { Saving = false; }
	}
}
