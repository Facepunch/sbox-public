namespace Editor.CodeEditors;

/// <summary>
/// Opens an event script from its Inspector row.
/// </summary>
[CustomEditor( typeof( Doo ) )]
public class DooControlWidget : ControlWidget
{
	DooScriptEditor _editor;

	/// <summary>
	/// Creates the event row and its clear button.
	/// </summary>
	public DooControlWidget( SerializedProperty property ) : base( property )
	{
		Layout = Layout.Row();
		Layout.Spacing = 4;
		Layout.Margin = 2;

		Layout.AddStretchCell();

		var clearBtn = Layout.Add( new IconButton( "clear" ) );
		clearBtn.ToolTip = "Clear";
		clearBtn.Background = Color.Transparent;
		clearBtn.OnClick = OnClearClicked;
		clearBtn.MaximumHeight = Theme.RowHeight - 4;
		clearBtn.FixedHeight = clearBtn.MaximumHeight;

		Cursor = CursorShape.Finger;
	}

	protected override void OnMouseClick( MouseEvent e )
	{
		base.OnMouseClick( e );

		OnEditClicked();
	}

	void OnEditClicked()
	{
		if ( _editor.IsValid() )
		{
			_editor.FocusWindow();
			return;
		}

		_editor = new DooScriptEditor( SerializedProperty );
	}

	void OnClearClicked()
	{
		SerializedProperty.Parent.NoteStartEdit( SerializedProperty );
		try
		{
			SerializedProperty.SetValue<Doo>( null );
		}
		finally
		{
			SerializedProperty.Parent.NoteFinishEdit( SerializedProperty );
		}
	}

	protected override void OnPaint()
	{
		base.OnPaint();

		var doo = SerializedProperty.GetValue<Doo>();
		var empty = doo is null || doo.IsEmpty();
		var iconRect = new Rect( LocalRect.Left + 4, LocalRect.Center.y - 8, 16, 16 );
		Paint.SetBrushAndPen( empty ? Theme.Blue.Desaturate( 0.33f ).WithAlpha( 0.4f ) : Theme.Blue );
		Paint.DrawRect( iconRect, 2 );

		var iconColor = Theme.Blue.Lighten( 10f ).Desaturate( 0.85f );
		Paint.Pen = empty ? iconColor.WithAlpha( 0.3f ) : iconColor;
		Paint.SetDefaultFont( 7 );
		Paint.DrawText( iconRect, "▶️", TextFlag.Center );

		Paint.SetDefaultFont();
		Paint.Pen = empty ? Theme.TextLight.WithAlpha( 0.5f ) : Theme.Blue.Lighten( 0.5f );
		Paint.DrawText( LocalRect.Shrink( 28, 4, 8, 4 ), empty ? "Empty" : doo.GetLabel(), TextFlag.LeftCenter );
	}
}
