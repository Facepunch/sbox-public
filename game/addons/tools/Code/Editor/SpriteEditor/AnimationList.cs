using Sandbox.UI.Construct;
using UI = Sandbox.UI;

namespace Editor.SpriteEditor;

internal sealed class AnimationList : Panel
{
	private readonly Window editor;
	private readonly Panel rows;

	internal AnimationList( Window editor )
	{
		this.editor = editor;
		AddClass( "asset-column" );
		var bar = AddChild<UI.Toolbar>();
		bar.AddButton( "Add Animation", "add", () => NameAnimation( null ) ).Tooltip = "Create an empty animation";
		rows = Add.Panel( "sprite-animations" );
	}

	internal void Refresh()
	{
		var animations = editor.Sprite.Animations;
		if ( !rows.Children.Cast<Row>().Select( row => row.Animation ).SequenceEqual( animations ) )
		{
			rows.DeleteChildren( true );
			foreach ( var animation in animations ) rows.AddChild( new Row( this, animation ) );
		}
		foreach ( var row in rows.Children.Cast<Row>() ) row.Refresh();
	}

	private void NameAnimation( Sprite.Animation source, bool duplicate = false )
	{
		var verb = duplicate ? "Duplicate" : source == null ? "Create" : "Rename";
		var initial = duplicate ? source.Name + " 2" : source?.Name ?? "";
		AssetDialog.Ask( this, verb + " Animation", "Animation name", initial, verb, name =>
		{
			if ( !duplicate && source?.Name == name ) return;
			var list = editor.Sprite.Animations;
			if ( name.Length == 0 || list.Any( a => (duplicate || a != source) && string.Equals( a.Name, name, StringComparison.OrdinalIgnoreCase ) ) )
			{
				editor.ShowError( "Each animation needs a unique, non-empty name." );
				return;
			}
			var result = duplicate ? Json.Deserialize<Sprite.Animation>( Json.Serialize( source ) ) : source ?? new Sprite.Animation();
			editor.Edit( $"{verb} Animation", () =>
			{
				result.Name = name;
				if ( source == null ) list.Add( result );
				else if ( duplicate ) list.Insert( list.IndexOf( source ) + 1, result );
			}, result );
		} );
	}

	private void Remove( Sprite.Animation animation )
	{
		var dialog = new AssetDialog( this, "Delete Animation", $"Delete '{animation.Name}' and its frames?" );
		dialog.Choice( "Cancel" );
		dialog.Choice( "Delete", () => editor.Edit( "Delete Animation", () => editor.Sprite.Animations.Remove( animation ) ), true );
	}

	private sealed class Row : AssetDragPanel
	{
		private readonly AnimationList owner;
		private readonly Sprite.Animation animation;
		internal Sprite.Animation Animation => animation;
		private readonly UI.Label label;
		private float start;
		private Row target;
		private bool below;
		private bool moved;

		internal Row( AnimationList owner, Sprite.Animation animation )
		{
			this.owner = owner;
			AcceptsFocus = true;
			this.animation = animation;
			AddClass( "sprite-animation" );
			Add.Icon( "drag_indicator" );
			label = Add.Label( animation.Name, "animation-name" );
			AddChild( new UI.Button( "", "content_copy", "iconbutton", () => owner.NameAnimation( animation, true ) ) ).Tooltip = "Duplicate animation";
			AddChild( new UI.Button( "", "delete", "iconbutton", () => owner.Remove( animation ) ) ).Tooltip = "Delete animation";
		}

		internal void Refresh()
		{
			SetClass( "active", owner.editor.Animation == animation );
			label.Text = animation.Name;
			Tooltip = $"{animation.Name} · {animation.Frames.Count} frames. Double-click to rename.";
		}

		protected override void OnMouseDown( MousePanelEvent e )
		{
			if ( e.Button != "mouseleft" || e.Target != this ) return;
			Focus();
			start = MousePosition.y;
			moved = false;
			TrackPointer( e );
		}

		protected override void OnMouseMove( MousePanelEvent e )
		{
			if ( !Tracking || MathF.Abs( MousePosition.y - start ) < 4 * ScaleToScreen ) return;
			moved = true;
			var y = MousePosition.y + Box.Rect.Top;
			target?.RemoveClass( "before after" );
			target = Parent.Children.OfType<Row>().FirstOrDefault( row => y >= row.Box.Rect.Top && y < row.Box.Rect.Bottom );
			if ( target == null ) return;
			below = y >= target.Box.Rect.Center.y;
			target.AddClass( below ? "after" : "before" );
		}

		protected override void PointerCancelled() => target?.RemoveClass( "before after" );

		protected override void PointerReleased( MousePanelEvent e )
		{
			target?.RemoveClass( "before after" );
			if ( !moved )
			{
				if ( owner.editor.Animation != animation ) owner.editor.Select( animation );
				return;
			}
			if ( target == null || target == this ) return;
			var list = owner.editor.Sprite.Animations;
			owner.editor.Edit( "Reorder Animations", () =>
			{
				list.Remove( animation );
				list.Insert( list.IndexOf( target.animation ) + (below ? 1 : 0), animation );
			} );
		}

		protected override void OnDoubleClick( MousePanelEvent e ) => owner.NameAnimation( animation );

		protected override void OnRightClick( MousePanelEvent e ) => PanelAssetEditor.ContextMenu( this, menu =>
		{
			menu.AddOption( "Rename...", "edit", () => owner.NameAnimation( animation ) );
			menu.AddOption( "Duplicate...", "content_copy", () => owner.NameAnimation( animation, true ) );
			menu.AddOption( "Delete...", "delete", () => owner.Remove( animation ) );
		} );
	}
}
