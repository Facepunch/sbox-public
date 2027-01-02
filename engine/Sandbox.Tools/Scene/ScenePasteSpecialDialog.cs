using System;

namespace Editor;

public sealed class ScenePasteSpecialDialog : Dialog
{
	public enum WorkPlaneAlignment
	{
		[Title( "Ignore workplanes, preserve alignment" )] Ignore,
		[Title( "Rotate from world to current workplane" )] World,
		[Title( "Rotate from clipboard to current workplane" )] Clipboard
	}

	public class PasteSpecialOptions
	{
		[Property, Title( "Number of Copies" ), Range( 1, 1000, slider: false ), Step( 1 )]
		public int Copies { get; set; } = 1;

		[Property, EnumDropdown, Title( "Workplane Alignment" ), Description( "Rotate the selection from world axes or the copied workplane to the current workplane." )]
		public WorkPlaneAlignment Alignment { get; set; }

		[Property, Title( "Start at Center of Original" ), Description( "Turn off to start at the workplane origin plus the first offset." )]
		public bool CenterOriginal { get; set; } = true;

		[Property, Title( "Group Copies" )]
		public bool GroupCopies { get; set; }

		[Property, Title( "Relative to Last Copy" ), Description( "Apply offset/rotation in local space of the previous copy." )]
		public bool RelativeToLast { get; set; }

		[Property, Title( "Offset (Accumulative)" )]
		public Vector3 Offset { get; set; }

		[Property, Title( "Rotation (Accumulative)" )]
		public Angles Rotation { get; set; }

		/// <summary>Each aligned copy moves as a unit, including its offsets and any relative rotations.</summary>
		public IEnumerable<Transform> Placements( Transform original, Rotation clipboard, Transform workPlane, Vector3? selectionCenter = null )
		{
			var aligned = Alignment != WorkPlaneAlignment.Ignore;
			var destination = aligned ? workPlane : Transform.Zero;
			var pivot = original.WithScale( 1 );
			if ( aligned )
			{
				var source = Alignment == WorkPlaneAlignment.Clipboard ? clipboard : global::Rotation.Identity;
				pivot = new Transform( selectionCenter ?? original.Position, source );
			}

			var local = aligned ? pivot.ToLocal( original ) : Transform.Zero.WithScale( original.Scale );
			var origin = CenterOriginal ? pivot.Position : destination.Position;
			var basis = !aligned && CenterOriginal ? original.Rotation : destination.Rotation;
			var previous = Transform.Zero;

			for ( int i = 0; i < Copies; i++ )
			{
				var step = CenterOriginal ? i : i + 1;
				previous = RelativeToLast && i > 0
					? previous.ToWorld( new Transform( Offset, Rotation.ToRotation() ) )
					: new Transform( origin + destination.Rotation * (Offset * step), basis * (Rotation * step).ToRotation() );

				yield return previous.ToWorld( local );
			}
		}
	}

	readonly PasteSpecialOptions _options = new();
	readonly Action<PasteSpecialOptions> _onSubmit;

	public ScenePasteSpecialDialog( Action<PasteSpecialOptions> onSubmit )
	{
		_onSubmit = onSubmit;

		Window.SetModal( true, true );
		Window.SetWindowIcon( "content_paste_go" );
		Window.Title = "Paste Special";
		Window.FixedSize = new Vector2( 480, 330 );

		Layout = Layout.Column();
		Layout.Margin = 16;
		Layout.Spacing = 8;

		var so = _options.GetSerialized();

		AddPropertyRow( so, nameof( PasteSpecialOptions.Copies ) );
		AddPropertyRow( so, nameof( PasteSpecialOptions.Alignment ) );
		AddPropertyRow( so, nameof( PasteSpecialOptions.CenterOriginal ) );
		AddPropertyRow( so, nameof( PasteSpecialOptions.GroupCopies ) );
		AddPropertyRow( so, nameof( PasteSpecialOptions.RelativeToLast ) );

		Layout.AddSpacingCell( 8 );

		AddPropertyRow( so, nameof( PasteSpecialOptions.Offset ) );
		AddPropertyRow( so, nameof( PasteSpecialOptions.Rotation ) );

		Layout.AddStretchCell();

		var footer = Layout.AddRow();
		footer.Spacing = 8;
		footer.AddStretchCell();

		var pasteButton = footer.Add( new Button.Primary( "Paste" ) );
		pasteButton.Clicked = Submit;

		footer.Add( new Button( "Cancel" ) { Clicked = Close } );
	}

	void AddPropertyRow( SerializedObject so, string propertyName )
	{
		var prop = so.GetProperty( propertyName );
		var row = Layout.AddRow();
		row.Spacing = 8;
		row.Add( new Label( prop.DisplayName ) { MinimumWidth = 140 } );
		row.Add( ControlWidget.Create( prop ), 1 );
	}

	void Submit()
	{
		_onSubmit?.Invoke( _options );
		Close();
	}

	[EditorEvent.Frame]
	void CheckKeys()
	{
		if ( !Window.IsValid() || !Window.Visible )
			return;

		if ( Application.IsKeyDown( KeyCode.Escape ) )
		{
			Close();
		}
		else if ( Application.IsKeyDown( KeyCode.Enter ) || Application.IsKeyDown( KeyCode.Return ) )
		{
			Submit();
		}
	}


	/// <summary>
	/// Apply grouping and selection to pasted objects.
	/// </summary>
	static void FinishAndSelect( List<GameObject> objects, PasteSpecialOptions options )
	{
		if ( options.GroupCopies && objects.Count > 0 )
		{
			var group = SceneEditorSession.Active.Scene.CreateObject();
			group.Name = objects.Count == 1 ? $"{objects[0].Name} (Copy)" : "Paste Group";

			foreach ( var go in objects )
				go.SetParent( group );

			EditorScene.Selection.Add( group );
		}
		else
		{
			foreach ( var go in objects )
				EditorScene.Selection.Add( go );
		}
	}

	internal static void Execute( PasteSpecialOptions options )
	{
		var text = EditorUtility.Clipboard.Paste();

		if ( string.IsNullOrWhiteSpace( text ) )
		{
			Log.Warning( "Paste Special: clipboard is empty. Copy some objects first." );
			return;
		}

		try
		{
			var session = SceneEditorSession.Active;
			var (serializedObjects, instances) = SceneInstanceClipboard.Read( session.Scene, text, out var clipboard );

			if ( !serializedObjects.Any() )
				return;

			using var scene = session.Scene.Push();

			using ( session.UndoScope( $"Paste Special ({options.Copies} copies)" ).WithGameObjectCreations().Push() )
			{
				EditorScene.Selection.Clear();

				var allPasted = new List<GameObject>();

				var originals = serializedObjects.Select( x => SceneInstanceClipboard.CopiedTransform( x ) ?? Transform.Zero ).ToArray();
				var center = originals.Aggregate( Vector3.Zero, ( sum, t ) => sum + t.Position ) / originals.Length;

				for ( int i = 0; i < serializedObjects.Length; i++ )
				{
					foreach ( var placement in options.Placements( originals[i], clipboard, session.WorkPlane, center ) )
					{
						var go = SceneInstanceClipboard.Paste( session.Scene, serializedObjects[i], instances );
						go.WorldTransform = placement;
						go.MakeNameUnique();
						allPasted.Add( go );
					}
				}

				FinishAndSelect( allPasted, options );
			}
		}
		catch ( Exception ex )
		{
			Log.Warning( $"Paste Special: clipboard doesn't contain valid scene objects. Copy some objects first. ({ex.Message})" );
		}
	}
}
