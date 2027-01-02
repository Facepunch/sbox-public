namespace Editor.MeshEditor;

partial class BevelTool
{
	public override Widget CreateToolSidebar() => new BevelToolWidget( this );

	public class BevelToolWidget : ToolSidebarWidget
	{
		private readonly BevelTool _tool;

		public BevelToolWidget( BevelTool tool )
		{
			_tool = tool;

			AddTitle( "Bevel Tool", "square_foot" );

			var group = AddGroup( "Properties" );
			var row = group.AddRow();
			row.Spacing = 8;

			var sheet = new ControlSheet();
			var serialized = _tool.GetSerialized();
			var property = serialized.GetProperty( tool._vertices ? nameof( Width ) : nameof( Parameters ) ).GetCustomizable();
			if ( !tool._vertices )
				property.AddAttribute( new DefaultValueAttribute( new BevelParameters() ) );
			serialized.OnPropertyStartEdit += _ => _tool.BeginParameterEdit();
			serialized.OnPropertyFinishEdit += OnParametersFinished;

			if ( tool._vertices && tool._targets.Any( target => target.HasCorners() ) )
			{
				sheet.AddRow( serialized.GetProperty( nameof( Steps ) ) );
				sheet.AddRow( serialized.GetProperty( nameof( Shape ) ) );
			}
			sheet.AddRow( property );
			row.Add( sheet );

			row = group.AddRow();
			row.Spacing = 4;

			var apply = new ToolActionButton( "Apply", "done", Theme.Green );
			apply.Clicked = Apply;
			apply.ToolTip = ShortcutTip( "Apply", "mesh.edge-bevel-apply" );
			row.Add( apply );

			var cancel = new ToolActionButton( "Cancel", "close" );
			cancel.Clicked = Cancel;
			cancel.ToolTip = ShortcutTip( "Cancel", "mesh.edge-bevel-cancel" );
			row.Add( cancel );

			Layout.AddStretchCell();

			_tool.UpdateBevel();
		}

		private void OnParametersFinished( SerializedProperty property )
		{
			_tool.CommitParameterEdit( $"Adjust Bevel {property.DisplayName}" );
		}

		[Shortcut( "mesh.edge-bevel-cancel", "ESC", typeof( SceneViewWidget ) )]
		private void Cancel()
		{
			_tool.Cancel();
		}

		[Shortcut( "mesh.edge-bevel-apply", "enter", typeof( SceneViewWidget ) )]
		private void Apply()
		{
			_tool.Apply();
		}
	}
}
