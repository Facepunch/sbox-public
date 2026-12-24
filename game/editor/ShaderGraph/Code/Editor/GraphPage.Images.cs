using Sandbox;
using Sandbox.UI;
using System;
using System.Collections.Generic;

namespace Editor.ShaderGraph;

internal sealed partial class GraphPage
{
	private void DropImages( PanelEvent e )
	{
		if ( e is not DropEvent { Files.Count: > 0 } drop ) return;
		foreach ( var file in drop.Files )
			if ( !TextureField.IsImage( file ) ) return;

		drop.Action = Sandbox.UI.DropAction.Copy;
		drop.StopPropagation();
		if ( drop.IsDrop ) AddImages( drop.Files, view.ScreenToCanvas( view.ScreenPositionToPanelPosition( drop.Position ) ) );
	}

	// Validate the entire drop before touching history. Never put a slow load into a different group or gesture.
	private async void AddImages( IReadOnlyList<string> files, Vector2 position )
	{
		var parent = level;
		var images = new GraphAssets.ImagePick[files.Count];
		try
		{
			for ( int i = 0; i < files.Count; i++ )
			{
				var path = AssetSystem.FindByPath( files[i] )?.RelativePath ?? files[i];
				images[i] = await GraphAssets.LoadImagePick( path );
				if ( !IsOpen || level != parent || !view.IsVisible ) return;
			}

			if ( view.IsEditing || document.History.PendingEdit != null ) throw new InvalidOperationException( "Finish the current edit and drop the images again." );
			EditSelection( files.Count == 1 ? "Add Texture" : "Add Textures", () =>
			{
				var ids = new string[images.Length];
				for ( int i = 0; i < images.Length; i++ )
				{
					var image = images[i];
					var offset = new Vector2( i % 4 * GraphLayout.ColumnSpacing, i / 4 * 216 );
					var node = document.AddNode( image.Kind, parent, position + offset );
					document.SetImage( node, image );
					ids[i] = node.Id;
				}
				document.History.NoteInsertion( parent, ids );
				return PlaceAdded( ids );
			} );
		}
		catch ( Exception error )
		{
			if ( IsOpen ) Report( error );
		}
	}
}
