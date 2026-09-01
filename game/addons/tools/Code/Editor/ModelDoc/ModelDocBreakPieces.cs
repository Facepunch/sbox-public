using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;

namespace Editor.ModelDoc;

internal sealed partial class ModelDocPreview
{
	private void DrawBreakPieces( ModelDocNode selected )
	{
		if ( !IsBreakPieceNode( selected ) || _presenter.Document is null )
			return;

		using var scope = Gizmo.Scope( "BreakPieces" );
		Gizmo.Draw.IgnoreDepth = true;

		foreach ( var piece in _presenter.Document.RootNode.SelfAndDescendants().Where( x => IsBreakPieceNode( x ) && x.ClassName != "BreakPieceList" ) )
		{
			var placement = GetBreakPiecePlacement( piece );
			var isSelected = piece.Equals( selected );

			Gizmo.Draw.Color = isSelected ? Color.Yellow : Color.Orange.WithAlpha( 0.5f );
			Gizmo.Draw.LineSphere( placement, 1.5f, 8 );
			Gizmo.Draw.Line( placement, placement + Vector3.Up * 4 );
			Gizmo.Draw.ScreenText( GetBreakPieceLabel( piece ), placement + Vector3.Up * 4, new Vector2( 6, 0 ), size: 11 );
		}

		if ( !selected.TryGetMember( "offset", out _ ) )
			return;

		var origin = GetBreakPiecePlacement( selected );
		if ( !Gizmo.Control.Position( "BreakPieceOffset", origin, out var moved ) )
			return;

		var delta = moved - origin;
		var offset = ModelDocKv3Read.Vector( selected, "offset", Vector3.Zero ) + delta;

		_presenter.SetNodeProperty( selected, "offset", ModelDocKv3Bridge.FromClr( offset ) );
	}

	private static bool IsBreakPieceNode( ModelDocNode node ) =>
		node is not null && node.ClassName.Contains( "BreakPiece", StringComparison.Ordinal );

	private Vector3 GetBreakPiecePlacement( ModelDocNode piece )
	{
		var offset = ModelDocKv3Read.Vector( piece, "offset", Vector3.Zero );
		var mode = ModelDocKv3Read.String( piece, "placement_mode" );

		if ( mode.Equals( "bone", StringComparison.OrdinalIgnoreCase ) &&
			BoneTransform( ModelDocKv3Read.String( piece, "placement_bone" ) ) is { } bone )
			return bone.PointToWorld( offset );

		if ( mode.Equals( "attachment", StringComparison.OrdinalIgnoreCase ) &&
			AttachmentTransform( ModelDocKv3Read.String( piece, "placement_attach" ) ) is { } attachment )
			return attachment.PointToWorld( offset );

		return offset;
	}

	private Transform? AttachmentTransform( string name ) =>
		string.IsNullOrWhiteSpace( name ) || PreviewSceneModel is not { } sceneModel ? null : sceneModel.GetAttachment( name );

	private static string GetBreakPieceLabel( ModelDocNode piece )
	{
		if ( piece.TryGetMember( "model", out var model ) && model is Kv3StringValue path && !string.IsNullOrWhiteSpace( path.Value ) )
			return System.IO.Path.GetFileNameWithoutExtension( path.Value );

		if ( piece.TryGetMember( "name", out var name ) && name is Kv3StringValue text && !string.IsNullOrWhiteSpace( text.Value ) )
			return text.Value;

		return piece.ClassName;
	}
}
