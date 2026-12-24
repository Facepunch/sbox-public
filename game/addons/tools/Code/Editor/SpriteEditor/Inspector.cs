using UI = Sandbox.UI;

namespace Editor.SpriteEditor;

internal sealed class Inspector : Panel
{
	private readonly Window editor;
	private readonly UI.ControlSheet sheet;
	private SerializedObject bound;

	internal Inspector( Window editor )
	{
		this.editor = editor;
		AddClass( "asset-properties sprite-inspector" );
		sheet = AddChild<UI.ControlSheet>();
	}

	internal void Bind()
	{
		if ( bound != null ) bound.OnPropertyChanged -= Changed;
		bound = editor.Animation?.GetSerialized();
		sheet.Target = bound?.Where( p => p.Name != nameof( Sprite.Animation.Name ) && p.Name != nameof( Sprite.Animation.Frames ) ).ToList();
		sheet.Rebuild();
		if ( bound != null ) bound.OnPropertyChanged += Changed;
	}

	private void Changed( SerializedProperty property ) => editor.Record( $"Modify {property.Name}", true );

	public override void OnDeleted()
	{
		if ( bound != null ) bound.OnPropertyChanged -= Changed;
		base.OnDeleted();
	}
}
