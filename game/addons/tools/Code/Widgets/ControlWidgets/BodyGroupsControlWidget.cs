namespace Editor;

[CustomEditor( typeof( ulong ), WithAllAttributes = new[] { typeof( Model.BodyGroupMaskAttribute ) } )]
public class BodyGroupsControlWidget : ControlWidget
{
	// garry: I hate this, the way it looks, the way it works.
	//		  We should make it a single informational line, that pops up
	//		  a selector with more details and edits when you click it.

	public override bool SupportsMultiEdit => true;

	public BodyGroupsControlWidget( SerializedProperty property ) : base( property )
	{
		Layout = Layout.Grid();
		Layout.Spacing = 2;

		AcceptDrops = true;

		Rebuild();
	}

	protected override void OnPaint()
	{

	}

	Model Model
	{
		get
		{
			if ( !SerializedProperty.TryGetAttribute<Model.BodyGroupMaskAttribute>( out var attr ) )
				return null;

			var modelProperty = SerializedProperty.Parent.GetProperty( attr.ModelParameter );
			if ( modelProperty is null )
				return null;

			if ( modelProperty.PropertyType == typeof( string ) )
			{
				var str = modelProperty.GetValue<string>();
				if ( string.IsNullOrWhiteSpace( str ) ) return default;
				return Model.Load( str );
			}

			return modelProperty.GetValue<Model>( null );
		}
	}

	/// <summary>
	/// Gets common body parts from multiple selected objects
	/// </summary>
	private HashSet<Model.BodyPart> GetCommonBodyParts()
	{
		HashSet<Model.BodyPart> commonBodyParts = null;

		foreach ( var property in SerializedProperty.MultipleProperties )
		{
			if ( !property.TryGetAttribute<Model.BodyGroupMaskAttribute>( out var attr ) )
				continue;

			var prop = property.Parent.GetProperty( attr.ModelParameter );
			if ( prop is null )
				continue;

			var model = prop.GetValue<Model>( null );

			//
			// Has no body parts, return empty set
			//
			if ( model is null || model.Parts.All.Count() == 0 )
				return new();

			var modelBodyParts = new HashSet<Model.BodyPart>( model.Parts.All.Where( x => x.Choices.Count > 1 ) );

			if ( commonBodyParts == null )
			{
				commonBodyParts = modelBodyParts;
			}
			else
			{
				commonBodyParts.IntersectWith( modelBodyParts );
			}

			if ( commonBodyParts.Count == 0 )
				break;
		}

		return commonBodyParts ?? new();
	}

	public void Rebuild()
	{
		Layout.Clear( true );

		IEnumerable<Model.BodyPart> bodyParts;

		if ( SerializedProperty.IsMultipleValues )
		{
			bodyParts = GetCommonBodyParts();
		}
		else
		{
			//
			// Single selection - get body parts directly from the model
			//
			var model = Model;
			if ( model is null )
			{
				Layout.Add( new Label( "No Model" ) );
				return;
			}

			bodyParts = model.Parts.All.Where( x => x.Choices.Count > 1 );
		}

		var totalParts = bodyParts.Sum( x => x.Choices.Count );
		if ( totalParts <= 1 )
		{
			Layout.Add( new Label( "None" ) );
			return;
		}

		var (mask, mixedBits) = GetSelection();

		var grid = Layout as GridLayout;
		grid.HorizontalSpacing = 8;
		grid.Spacing = 2;

		int i = 0;
		foreach ( var part in bodyParts )
		{
			if ( part.Choices.Count <= 1 )
				continue;

			grid.AddCell( 0, i, new Label( $"{part.Name}:", this ) );
			var select = grid.AddCell( 1, i, new ComboBox( this ) );
			var mixed = (mixedBits & part.Mask) != 0;

			// Procedural meshes can share a name. Use the choice index for selection.
			var choices = part.Choices;
			var showIndex = choices.DistinctBy( x => x.Name ).Count() != choices.Count;
			for ( int index = 0; index < choices.Count; index++ )
			{
				var choice = choices[index];
				var label = choice.Name;
				if ( string.IsNullOrWhiteSpace( label ) )
					label = $"Choice {index}";
				else if ( showIndex )
					label = $"{label} ({index})";

				select.AddItem( label, selected: !mixed && (mask & part.Mask) == choice.Mask );
			}

			if ( mixed )
			{
				// Keep the real choices at their model indices, including choice zero.
				select.AddItem( "Multiple Values", enabled: false );
				select.CurrentIndex = choices.Count;
			}

			// Populating the combo changes its index too. Refreshing the inspector must never write a mask.
			select.ItemChanged += () =>
			{
				var index = select.CurrentIndex;
				if ( (uint)index < choices.Count )
					SetModelMask( part, choices[index] );
			};

			i++;
		}

		grid.SetColumnStretch( 0, 1 );

		FixedHeight = (Theme.RowHeight + grid.Spacing) * i;
		grid.Margin = new( 0, 0, 0, 2 );
	}

	protected override void OnValueChanged()
	{
		Rebuild();
	}

	private ulong GetMask( SerializedProperty property ) => property.GetValue<ulong?>() ?? Model?.Parts.DefaultMask ?? 0;

	private (ulong Mask, ulong MixedBits) GetSelection()
	{
		var mask = GetMask( SerializedProperty );
		ulong mixedBits = 0;
		if ( SerializedProperty.IsMultipleValues )
		{
			foreach ( var property in SerializedProperty.MultipleProperties )
				mixedBits |= mask ^ GetMask( property );
		}

		return (mask, mixedBits);
	}

	private void SetModelMask( Model.BodyPart part, Model.BodyPart.Choice choice )
	{
		PropertyStartEdit();

		foreach ( var property in SerializedProperty.MultipleProperties )
			property.SetValue( (GetMask( property ) & ~part.Mask) | choice.Mask );

		PropertyFinishEdit();
	}

	protected override int ValueHash
	{
		get
		{
			var hc = new HashCode();
			hc.Add( GetSelection() );
			hc.Add( Model );

			if ( Model is not null )
			{
				foreach ( var val in Model.Parts.All )
				{
					hc.Add( val );
				}
			}

			return hc.ToHashCode();
		}
	}
}
