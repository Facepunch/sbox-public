
namespace Editor.MeshEditor;

partial class EdgeCutTool
{
	public override Widget CreateToolSidebar() => new EdgeCutToolWidget( this );

	public class EdgeCutToolWidget : ToolSidebarWidget
	{
		private readonly EdgeCutTool _tool;

		public EdgeCutToolWidget( EdgeCutTool tool )
		{
			_tool = tool;

			AddTitle( "Edge Cut Tool", "polyline" );

			var group = AddGroup( "Properties" );
			var serialized = tool.GetSerialized();
			var property = serialized.GetProperty( nameof( EdgeCutTool.LoopMode ) );
			group.Add( ControlSheetRow.Create( property ) );

			var row = Layout.AddRow();
			row.Spacing = 4;

			var apply = new ToolActionButton( "Apply", "done", Theme.Green );
			apply.Clicked = Apply;
			apply.ToolTip = ShortcutTip( "Apply", "mesh.edge-cut-apply" );
			row.Add( apply );

			var cancel = new ToolActionButton( "Cancel", "close" );
			cancel.Clicked = Cancel;
			cancel.ToolTip = ShortcutTip( "Cancel", "mesh.edge-cut-cancel" );
			row.Add( cancel );

			Layout.AddStretchCell();

			AddShortcuts(
				("Apply Cut", "Enter / Space"),
				("Cancel Cut", "Esc"),
				("Toggle Loop Mode", "V")
			);
		}

		[Shortcut( "mesh.edge-cut-apply", "enter", typeof( SceneViewWidget ) )]
		void Apply() => _tool.Apply();

		[Shortcut( "mesh.confirm", "Space", typeof( SceneViewWidget ) )]
		void Confirm() => Apply();

		[Shortcut( "mesh.edge-cut-cancel", "ESC", typeof( SceneViewWidget ) )]
		void Cancel() => _tool.Cancel();

		[Shortcut( "mesh.edge-cut-loop", "V", typeof( SceneViewWidget ) )]
		void ToggleLoopMode() => _tool.ToggleLoopMode();
	}
}
