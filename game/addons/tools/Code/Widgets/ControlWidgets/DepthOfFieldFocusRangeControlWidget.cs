namespace Editor;

[CustomEditor( typeof( float ), NamedEditor = "depth-of-field-focus-range" )]
public sealed class DepthOfFieldFocusRangeControlWidget : ControlWidget
{
	public override bool SupportsMultiEdit => false;

	public DepthOfFieldFocusRangeControlWidget( SerializedProperty property ) : base( property )
	{
		Layout = Layout.Column();
		Layout.Spacing = 2;
		Layout.Add( new FloatControlWidget( property ) );

		var button = Layout.Add( new Button( "Pick Focus", "center_focus_strong" ) );
		button.FixedHeight = Theme.RowHeight;
		button.HorizontalSizeMode = SizeMode.CanGrow;
		button.Clicked = PickFocus;
	}

	protected override void OnPaint()
	{
	}

	private void PickFocus()
	{
		var focalDistance = SerializedProperty.Parent?.GetProperty( nameof( DepthOfField.FocalDistance ) );
		var session = SceneEditorSession.Resolve( SerializedProperty.GetContainingGameObject() ) as SceneEditorSession;
		var target = focalDistance?.Parent?.Targets.OfType<DepthOfField>().FirstOrDefault();

		if ( session is null || !target.IsValid() )
			return;

		// Restores a running pick's preview first, so it isn't taken as the original
		ScenePositionPicker.Cancel();
		var originalDistance = focalDistance.As.Float;

		static float GetDistance( ScenePoint point )
		{
			return point.ViewDepth.Clamp( 1.0f, 16000.0f );
		}

		void SetDistance( ScenePoint point )
		{
			if ( target.IsValid() )
				focalDistance.As.Float = GetDistance( point );
		}

		void Finish( ScenePoint point )
		{
			if ( !target.IsValid() )
				return;

			var pickedDistance = GetDistance( point );
			focalDistance.As.Float = originalDistance;

			using ( session.UndoScope( "Pick Depth Of Field Focus" ).WithComponentChanges( target ).Push() )
			{
				focalDistance.As.Float = pickedDistance;
			}
		}

		void Cancel()
		{
			if ( target.IsValid() )
				focalDistance.As.Float = originalDistance;
		}

		ScenePositionPicker.Start(
			session,
			point => $"{GetDistance( point ):0.##} units",
			SetDistance,
			Finish,
			Cancel
		);
	}
}
