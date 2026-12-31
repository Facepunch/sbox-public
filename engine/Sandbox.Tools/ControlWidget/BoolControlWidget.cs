namespace Editor;

[CustomEditor( typeof( bool ) )]
public class BoolControlWidget : ControlWidget
{
	public string Icon { get; set; }

	public bool IsChecked => SerializedProperty.As.Bool;

	public override bool SupportsMultiEdit => true;

	public override TextFlag CellAlignment => TextFlag.LeftCenter;

	public BoolControlWidget( SerializedProperty property ) : base( property )
	{
		Tint = Theme.Primary;
		Cursor = CursorShape.Finger;
		MinimumWidth = Theme.RowHeight;
		HorizontalSizeMode = SizeMode.CanShrink; // don't grow this

		if ( property.TryGetAttribute<IconAttribute>( out var icon ) )
		{
			Icon = icon.Value;
			Tint = icon.ForegroundColor ?? Tint;
		}
	}

	public override void StartEditing()
	{
		if ( IsControlDisabled ) return;

		PropertyStartEdit();
		SerializedProperty.As.Bool = !SerializedProperty.As.Bool;
		PropertyFinishEdit();
		SignalValuesChanged();
	}

	protected override Vector2 SizeHint()
	{
		return new Vector2( Theme.RowHeight, Theme.RowHeight );
	}

	protected override Vector2 MinimumSizeHint()
	{
		return new Vector2( Theme.RowHeight, Theme.RowHeight );
	}

	protected override void OnDoubleClick( MouseEvent e )
	{
		// ignore
	}

	protected override void OnMousePress( MouseEvent e )
	{
		if ( IsControlDisabled ) return;

		PropertyStartEdit();
		e.Accepted = true;
	}

	protected override void OnMouseReleased( MouseEvent e )
	{
		if ( IsControlDisabled ) return;

		SerializedProperty.As.Bool = !SerializedProperty.As.Bool;
		e.Accepted = true;
		PropertyFinishEdit();
		SignalValuesChanged();
	}

	protected override void OnPaint()
	{
		Paint.Antialiasing = true;
		Paint.TextAntialiasing = true;

		var on = SerializedProperty.As.Bool;
		var different = SerializedProperty.IsMultipleDifferentValues;

		if ( Icon is null )
		{
			Theme.DrawTick( LocalRect.Align( 16, TextFlag.Center ), Tint, on && !different, different, !IsControlDisabled );
			return;
		}

		// One with an icon is a button that stays down
		var rect = LocalRect.Shrink( 2 );
		var amount = Paint.Fade( Paint.FadeSlot.Active, on || different );
		var color = Color.Lerp( Theme.TextLight.WithAlpha( 0.6f + 0.4f * Paint.HoverAmount ), Tint, amount );
		if ( IsControlDisabled ) color = color.WithAlphaMultiplied( 0.5f );

		Paint.ClearPen();
		Paint.SetBrush( Tint.WithAlpha( 0.16f * amount ) );
		Paint.DrawRect( rect, 3 );
		Theme.DrawHover( rect, 3 );

		Paint.SetPen( color );
		Paint.DrawIcon( rect, different ? "remove" : Icon, 13, TextFlag.Center );
	}
}
