using Sandbox.UI;

namespace Editor.MeshEditor;

partial class PrimitiveTool
{
	public override Widget CreateToolSidebar()
	{
		return new PrimitiveToolWidget( this );
	}

	public class PrimitiveToolWidget : ToolSidebarWidget
	{
		readonly PrimitiveTool _tool;
		readonly Widget _settingsWidget;
		readonly Button _createButton;
		readonly Button _cancelButton;
		readonly SidebarTitle _title;

		void OnEditorSelected( Type type )
		{
			_tool.SelectEditor( type );

			UpdateTitle();
			BuildSettings();
		}

		void BuildSettings()
		{
			using var x = SuspendUpdates.For( this );

			var widget = _tool.Editor?.CreateWidget();
			if ( widget is null )
			{
				_settingsWidget.Hide();
			}
			else
			{
				_settingsWidget.Layout.Clear( true );
				_settingsWidget.Layout.Add( widget );
				_settingsWidget.Show();
			}
		}

		[EditorEvent.Frame]
		public void Frame()
		{
			UpdateButtons();
		}

		[EditorEvent.Hotload]
		public void Hotload()
		{
			UpdateTitle();
			BuildSettings();
		}

		void UpdateButtons()
		{
			_createButton?.Enabled = _tool.Editor is not null && _tool.Editor.CanBuild;
			_cancelButton?.Enabled = _tool.Editor is not null && _tool.Editor.InProgress;
		}

		void UpdateTitle()
		{
			var type = EditorTypeLibrary.GetType( _tool.Editor?.GetType() );
			if ( type is null ) return;

			_title.Icon = type.Icon;
			_title.Title = $"Create {type.Title}";
		}

		public PrimitiveToolWidget( PrimitiveTool tool ) : base()
		{
			_tool = tool;

			_title = AddTitleWidget( null, null );
			UpdateTitle();

			{
				var picker = AddLabeled( "Make", new PrimitiveTypePicker( this, "Primitive" ) );
				picker.SetItems( GetBuilderTypes() );
				picker.SelectType( tool.Editor?.GetType() );
				picker.TypeSelected = type => OnEditorSelected( type.TargetType );
			}

			{
				_settingsWidget = new ToolSidebarWidget( this );
				_settingsWidget.Layout.Margin = new Margin( 0, 2, 0, 0 );
				Layout.Add( _settingsWidget );

				BuildSettings();
			}

			{
				Layout.AddSpacingCell( 8 );

				var row = Layout.AddRow();
				row.Spacing = 4;

				_createButton = row.Add( new ToolActionButton( "Create", "done", Theme.Green )
				{
					Clicked = Create,
					ToolTip = ShortcutTip( "Create", "mesh.primitive-tool-create" ),
				} );

				_cancelButton = row.Add( new ToolActionButton( "Cancel", "close" )
				{
					Clicked = Cancel,
					ToolTip = ShortcutTip( "Cancel", "mesh.primitive-tool-cancel" )
				} );

				UpdateButtons();
			}

			Layout.AddStretchCell();
		}

		[Shortcut( "mesh.primitive-tool-create", "enter", typeof( SceneViewWidget ) )]
		void Create() => _tool.Create();

		[Shortcut( "mesh.confirm", "Space", typeof( SceneViewWidget ) )]
		void Confirm() => Create();

		[Shortcut( "mesh.primitive-tool-cancel", "ESC", typeof( SceneViewWidget ) )]
		void Cancel() => _tool.Cancel();

		static IEnumerable<TypeDescription> GetBuilderTypes()
		{
			return EditorTypeLibrary.GetTypes<PrimitiveEditor>()
				.Where( x => !x.IsAbstract );
		}
	}
}

internal sealed class PrimitiveTypePicker : Button
{
	readonly string _typeName;
	IReadOnlyList<TypeDescription> _items = [];

	public Action<TypeDescription> TypeSelected { get; set; }

	public PrimitiveTypePicker( Widget parent, string typeName ) : base( parent )
	{
		_typeName = typeName;
		FixedHeight = Theme.RowHeight;
		HorizontalSizeMode = SizeMode.Flexible;
		Clicked = OpenPicker;
	}

	protected override void OnPaint()
	{
		Theme.DrawButtonBox( LocalRect, Theme.ButtonBackground, Enabled );

		var rect = LocalRect.Shrink( 8, 0 );
		var color = Color.Lerp( Theme.Text, Color.White, Paint.HoverAmount );

		Paint.SetPen( color );
		Paint.DrawIcon( rect with { Width = 16 }, Icon, 16 );
		Paint.DrawIcon( rect with { Left = rect.Right - 14 }, "expand_more", 14 );

		Paint.SetDefaultFont();
		Paint.DrawText( rect.Shrink( 22, 0, 18, 0 ), Text, TextFlag.LeftCenter | TextFlag.SingleLine );
	}

	public void SetItems( IEnumerable<TypeDescription> items )
	{
		_items = items.OrderBy( x => x.Title ).ToArray();
	}

	public void SelectType( Type type )
	{
		var selected = _items.FirstOrDefault( x => x.TargetType == type );
		Text = selected is null ? $"Select {_typeName}..." : selected.Title;
		Icon = selected?.Icon ?? "category";
		ToolTip = selected?.Description;
	}

	void OpenPicker()
	{
		var popup = new AdvancedDropdownPopup( this );
		popup.Dropdown.RootTitle = $"{_typeName} Types";
		popup.Dropdown.SearchPlaceholderText = $"Find {_typeName} Types";
		popup.Dropdown.OnBuildItems = root =>
		{
			foreach ( var type in _items )
			{
				root.Add( new AdvancedDropdownItem( type.Title, type.Icon, type )
				{
					Description = type.Description,
					Tooltip = type.Description
				} );
			}
		};

		popup.OnSelect = value =>
		{
			if ( value is not TypeDescription type )
				return;

			SelectType( type.TargetType );
			TypeSelected?.Invoke( type );
		};
		popup.Dropdown.Rebuild();
		popup.OpenAt( ScreenRect.BottomLeft, animateOffset: new Vector2( 0, -4 ) );
	}
}
