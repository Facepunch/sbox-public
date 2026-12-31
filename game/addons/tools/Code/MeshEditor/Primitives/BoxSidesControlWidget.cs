namespace Editor.MeshEditor;

[CustomEditor( typeof( BlockPrimitive.Side ), NamedEditor = "horizontal-box-sides" )]
internal sealed class BoxSidesControlWidget : ControlWidget
{
	const int Gap = 2;
	static readonly Vector2 FaceSize = new( 52, 24 );

	readonly List<(Button Button, BlockPrimitive.Side Side)> _faces = [];

	public override bool IsWideMode => true;

	public BoxSidesControlWidget( SerializedProperty property ) : base( property )
	{
		Layout = Layout.Grid();
		FixedHeight = FaceSize.y * 3 + Gap * 2;
		PaintBackground = false;

		BuildUI();
	}

	void BuildUI()
	{
		Layout.Clear( true );
		_faces.Clear();

		var grid = Layout.Grid();
		grid.Spacing = Gap;
		((GridLayout)Layout).AddCell( 0, 0, grid, alignment: TextFlag.Center );

		(BlockPrimitive.Side Side, int Column, int Row, string Axis)[] faces =
		[
			(BlockPrimitive.Side.Top, 2, 0, "+Z"),
			(BlockPrimitive.Side.Back, 0, 1, "-Y"),
			(BlockPrimitive.Side.Left, 1, 1, "-X"),
			(BlockPrimitive.Side.Front, 2, 1, "+Y"),
			(BlockPrimitive.Side.Right, 3, 1, "+X"),
			(BlockPrimitive.Side.Bottom, 2, 2, "-Z")
		];

		foreach ( var (side, column, row, axis) in faces )
		{
			var button = new Button
			{
				FixedSize = FaceSize,
				ToolTip = $"{side} ({axis})",
				Clicked = () => Toggle( side ),
				OnPaintOverride = () => PaintFace( side )
			};

			_faces.Add( (button, side) );
			grid.AddCell( column, row, button );
		}

		UpdateFaces();
	}

	protected override void OnValueChanged() => UpdateFaces();

	void Toggle( BlockPrimitive.Side side )
	{
		var value = SerializedProperty.GetValue<BlockPrimitive.Side>();
		value ^= side;

		PropertyStartEdit();
		SerializedProperty.SetValue( value );
		PropertyFinishEdit();
		SignalValuesChanged();
	}

	void UpdateFaces()
	{
		foreach ( var (button, _) in _faces )
		{
			button.Enabled = !IsControlDisabled;
			button.Update();
		}
	}

	bool PaintFace( BlockPrimitive.Side side )
	{
		var selected = (SerializedProperty.GetValue<BlockPrimitive.Side>() & side) != 0;
		var disabled = IsControlDisabled;

		// The faces that get made are raised, and there's a hole where the others would be
		var fill = selected ? Color.Lerp( Theme.ButtonBackground, Color.White, 0.1f ) : Theme.ControlBackground;

		Paint.Antialiasing = true;
		Paint.ClearPen();
		Paint.SetBrush( disabled ? fill.WithAlpha( 0.5f ) : fill );
		Paint.DrawRect( Paint.LocalRect, 3 );
		if ( !disabled ) Theme.DrawHover( Paint.LocalRect, 3 );

		Paint.SetDefaultFont( 8 );
		Paint.SetPen( (selected ? Theme.Text : Theme.TextLight.WithAlphaMultiplied( 0.6f )).WithAlphaMultiplied( disabled ? 0.4f : 1 ) );
		Paint.DrawText( Paint.LocalRect, side.ToString(), TextFlag.Center );
		return true;
	}
}
