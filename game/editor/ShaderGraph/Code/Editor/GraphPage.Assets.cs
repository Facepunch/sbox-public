using Sandbox;
using Sandbox.UI;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace Editor.ShaderGraph;

internal sealed partial class GraphPage
{
	private void DropAssets( PanelEvent e )
	{
		if ( e is not DropEvent { Files.Count: > 0 } drop ) return;
		foreach ( var file in drop.Files )
			if ( !GraphAssets.IsFunctionFile( file ) && !TextureField.IsImage( file ) ) return;

		drop.Action = Sandbox.UI.DropAction.Copy;
		drop.StopPropagation();
		if ( drop.IsDrop )
			_ = AddAssetsAsync( drop.Files, view.ScreenToCanvas( view.ScreenPositionToPanelPosition( drop.Position ) ) );
	}

	internal Task AddFunctionAsync( string asset, Vector2? position = null ) =>
		AddAssetsAsync( [asset], position ?? (view.ViewMin + view.ViewMax) / 2 );

	// Resolve the whole drop before starting a single undo step.
	private async Task AddAssetsAsync( IReadOnlyList<string> files, Vector2 position )
	{
		var parent = level;
		var expected = CurrentRevision;
		var functions = new List<GraphDocument.FunctionReference>();
		var images = new List<GraphAssets.ImagePick>();
		try
		{
			foreach ( var file in files )
			{
				if ( GraphAssets.IsFunctionFile( file ) )
					functions.Add( await GraphAssets.LoadFunctionAsync( path, file ) );
				else
					images.Add( await GraphAssets.LoadImagePick( AssetSystem.FindByPath( file )?.RelativePath ?? file ) );

				if ( !IsOpen || level != parent || !view.IsVisible ) return;
			}

			CheckRevision( expected );
			if ( view.IsEditing || document.History.PendingEdit != null ) throw new InvalidOperationException( "Finish the current edit and try again." );

			var title = files.Count > 1 ? "Add Assets" : functions.Count == 1 ? "Add Function" : "Add Texture";
			EditSelection( title, () =>
			{
				var ids = new List<string>( files.Count );
				Vector2 NextPosition() => position + new Vector2( ids.Count % 4 * GraphLayout.ColumnSpacing, ids.Count / 4 * 216 );

				foreach ( var function in functions )
					ids.Add( document.AddFunction( function, NextPosition(), parent ).Id );

				foreach ( var image in images )
				{
					var node = document.AddNode( image.Kind, parent, NextPosition() );
					document.SetImage( node, image );
					ids.Add( node.Id );
				}

				document.History.NoteInsertion( parent, ids );
				return PlaceAdded( ids.ToArray() );
			} );
		}
		catch ( Exception error )
		{
			if ( IsOpen ) Report( error );
		}
	}
}
