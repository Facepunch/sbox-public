using Sandbox.ModelDoc.Document;
using Sandbox.ModelDoc.Editing;
using Sandbox.UI.Construct;

namespace Editor.ModelDoc;

internal sealed class ModelDocHandPoseEditor : Panel
{
	private static readonly string[] s_originKeys = ["origin_left", "origin_right"];
	private static readonly string[] s_anglesKeys = ["angles_left", "angles_right"];
	private static readonly string[] s_extentKeys = ["extent_origin_left", "extent_origin_right"];

	private readonly ModelDocPresenter _presenter;
	private readonly ModelDocNode _node;

	public static bool IsHandPosePair( ModelDocNode node ) =>
		node.ClassName == "GenericGameData" &&
		GetKeys( node ) is { } keys &&
		keys.Find( "origin_left" ) is not null &&
		keys.Find( "origin_right" ) is not null;

	public ModelDocHandPoseEditor( ModelDocPresenter presenter, ModelDocNode node )
	{
		_presenter = presenter;
		_node = node;
		AddClass( "modeldoc-hand-pose" );

		Add.Label( "Hand Pose Pair", "section-title" );
		CreateMirrorRow( "Mirror Left to Right", 0 );
		CreateMirrorRow( "Mirror Right to Left", 1 );

		var zero = ModelDocNodeUi.Row( this, "hand-pose-row" );
		zero.Add.Label( "Zero-Out Extent", "hand-pose-label" );
		ModelDocNodeUi.Button( zero, "Left", "back_hand", () => ZeroExtent( 0 ) );
		ModelDocNodeUi.Button( zero, "Right", "front_hand", () => ZeroExtent( 1 ) );
	}

	private void CreateMirrorRow( string title, int from )
	{
		var row = ModelDocNodeUi.Row( this, "hand-pose-row" );
		row.Add.Label( title, "hand-pose-label" );

		foreach ( var (label, axis) in new[] { ("X", Vector3.Left), ("Y", Vector3.Backward), ("Z", Vector3.Down) } )
		{
			var mirror = axis;
			ModelDocNodeUi.Button( row, label, null, () => Mirror( from, mirror ) );
		}
	}

	// Negates the position on the axis and mirrors the rotation basis on the same axis
	private void Mirror( int from, Vector3 mirror )
	{
		if ( GetKeys( _node ) is not { } keys )
			return;

		var to = from == 0 ? 1 : 0;
		var updated = keys.Clone() as Kv3ObjectValue;

		SetMember( updated, s_originKeys[to], ReadVector( keys, s_originKeys[from] ) * mirror );
		SetMember( updated, s_extentKeys[to], ReadVector( keys, s_extentKeys[from] ) * mirror );

		var rotation = Rotation.From( new Angles( ReadVector( keys, s_anglesKeys[from] ) ) );
		var mirrored = Rotation.LookAt( rotation.Forward * mirror, rotation.Up * mirror );
		SetMember( updated, s_anglesKeys[to], mirrored.Angles() );

		Write( updated );
		_presenter.ReportStatus( $"Mirrored hand pose to the {(to == 0 ? "left" : "right")}." );
	}

	private void ZeroExtent( int side )
	{
		if ( GetKeys( _node ) is not { } keys )
			return;

		var updated = keys.Clone() as Kv3ObjectValue;
		SetMember( updated, s_extentKeys[side], ReadVector( keys, s_originKeys[side] ) );
		Write( updated );
		_presenter.ReportStatus( $"Zeroed the {(side == 0 ? "left" : "right")} extent." );
	}

	private void Write( Kv3ObjectValue keys )
	{
		_presenter.SetNodeProperty( _node, "game_keys", keys );
		_presenter.FinishContinuousEdit();
	}

	private static Kv3ObjectValue GetKeys( ModelDocNode node ) =>
		node.TryGetMember( "game_keys", out var value ) ? value as Kv3ObjectValue : null;

	private static Vector3 ReadVector( Kv3ObjectValue keys, string name ) =>
		ModelDocKv3Read.Vector( keys.Find( name )?.Value );

	private static void SetMember( Kv3ObjectValue keys, string name, object value )
	{
		keys.Members.RemoveAll( x => x.Name == name );
		keys.Members.Add( new Kv3Member( name, ModelDocKv3Bridge.FromClr( value ) ) );
	}
}
