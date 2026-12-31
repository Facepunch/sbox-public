namespace Editor;

/// <summary>Show rotation properties as pitch, yaw and roll in panel inspectors.</summary>
[CustomEditor( typeof( Rotation ) )]
internal sealed class RotationControl : BaseControl
{
	public override bool SupportsMultiEdit => true;
	public override bool IsWideMode => true;

	private readonly VectorControl editor;

	public RotationControl()
	{
		Style.FlexGrow = 1;
		Style.MinWidth = 0;
		editor = AddChild<VectorControl>();
	}

	public override void Rebuild()
	{
		if ( Property == null ) return;

		// Give each target its own angles so editing one axis preserves the other two.
		var targets = new MultiSerializedObject();
		foreach ( var property in Property.MultipleProperties )
		{
			var target = new RotationAngles( property ).GetSerialized();
			target.OnPropertyStartEdit += _ =>
			{
				property.OnStartEdit?.Invoke( property );
				property.Parent?.NoteStartEdit( property );
			};
			target.OnPropertyFinishEdit += _ =>
			{
				property.OnFinishEdit?.Invoke( property );
				property.Parent?.NoteFinishEdit( property );
			};
			targets.Add( target );
		}
		targets.Rebuild();
		editor.Property = targets.GetProperty( nameof( RotationAngles.Value ) );
	}

	private sealed class RotationAngles( SerializedProperty property )
	{
		private Rotation rotation;
		private Angles angles;

		// Keep the entered representation until the underlying rotation changes externally.
		// Converting back on every edit would make angles jump at 90 or 180 degrees.
		public Angles Value
		{
			get
			{
				var current = property.GetValue<Rotation>();
				if ( !current.Equals( rotation ) )
				{
					rotation = current;
					angles = current.Angles();
				}
				return angles;
			}
			set
			{
				angles = value;
				rotation = value.ToRotation();
				property.SetValue( rotation );
			}
		}
	}
}
