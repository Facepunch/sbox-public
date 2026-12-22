namespace Editor;

using Sandbox.Engine;

[CustomEditor( typeof( MaterialAccessor ) )]
public class MaterialAccessorControlWidget : ControlWidget
{
	public override bool IncludeLabel => false;

	public MaterialAccessorControlWidget( SerializedProperty property ) : base( property )
	{
		Layout = Layout.Column();

		Rebuild();
	}

	protected override void OnPaint()
	{

	}

	public void Rebuild()
	{
		Layout.Clear( true );
		Layout.Spacing = 2;

		var accessor = SerializedProperty.GetValue<MaterialAccessor>();

		for ( int i = 0; i < accessor.Count; i++ )
		{
			Layout.Add( new MaterialIndex( SerializedProperty, i ) );
		}
	}

	protected override void OnValueChanged()
	{
		Rebuild();
	}
}


/// <summary>
/// One material slot: the material it draws (the model's, or an override), a revert for the override, and the material's
/// sheet opened in place below it. The sheet edits the material itself, so the edit shows everywhere it's used.
/// </summary>
file class MaterialIndex : Widget
{
	SerializedProperty prop;
	int index;

	IconButton revertButton;
	IconButton editButton;
	MaterialSheetWidget sheet;
	Material sheetFor;

	/// <summary>Slots open for editing, by component and slot, so a rebuilt inspector opens them again.</summary>
	static readonly HashSet<(Guid, int)> opened = new();

	public MaterialIndex( SerializedProperty serialized, int index )
	{
		this.prop = serialized;
		this.index = index;

		Layout = Layout.Column();
		Layout.Spacing = 2;

		var row = Layout.AddRow();
		row.Spacing = 2;

		var sp = TypeLibrary.CreateProperty( $"Index {index}", GetMaterialValue, SetMaterialValue, null, serialized.Parent );

		var resourceWidget = new ResourceControlWidget( sp );
		resourceWidget.FixedHeight = Theme.RowHeight;
		row.Add( resourceWidget, 1 );

		editButton = row.Add( new IconButton( "tune", ToggleSheet ) { ToolTip = "Edit this material here" } );
		editButton.Bind( "Enabled" ).From( () => AssetOf( GetMaterialValue() ) is not null, null );

		revertButton = row.Add( new IconButton( "replay", Revert ) { ToolTip = "Revert Override" } );
		revertButton.Enabled = HasOverride();
		revertButton.Bind( "Enabled" ).From( HasOverride, null );

		resourceWidget.Tint = Theme.TextLight;
		resourceWidget.Bind( "Tint" ).From( () => HasOverride() ? Theme.Green : Color.Gray, null );

		if ( opened.Contains( Key ) ) OpenSheet();
	}

	(Guid, int) Key => (prop.Parent?.Targets.FirstOrDefault() is Component c ? c.Id : Guid.Empty, index);

	static Asset AssetOf( Material material ) => material is null || string.IsNullOrWhiteSpace( material.ResourcePath ) ? null : AssetSystem.FindByPath( material.ResourcePath );

	void ToggleSheet()
	{
		if ( sheet.IsValid() )
		{
			CloseSheet();
			opened.Remove( Key );
			return;
		}

		if ( OpenSheet() ) opened.Add( Key );
	}

	bool OpenSheet()
	{
		var material = GetMaterialValue();
		if ( AssetOf( material ) is not { } asset ) return false;

		CloseSheet();
		sheet = new MaterialSheetWidget( this, asset ) { ShowsPacks = true };
		sheetFor = material;
		Layout.Add( sheet );
		editButton.IsActive = true;
		return true;
	}

	void CloseSheet()
	{
		sheet?.Destroy();
		sheet = null;
		sheetFor = null;
		editButton.IsActive = false;
	}

	[EditorEvent.Frame]
	void Frame()
	{
		// The slot draws another material now (an override set or cleared): the sheet follows it
		if ( sheet.IsValid() && GetMaterialValue() != sheetFor ) OpenSheet();
	}

	bool HasOverride()
	{
		var p = prop.GetValue<MaterialAccessor>();
		return p.HasOverride( index );
	}

	void Revert()
	{
		SetMaterialValue( default );
	}

	Material GetMaterialValue()
	{
		var p = prop.GetValue<MaterialAccessor>();

		if ( p.HasOverride( index ) )
			return p.GetOverride( index );

		return p.GetOriginal( index );
	}

	void SetMaterialValue( Material value )
	{
		prop.GetValue<MaterialAccessor>().SetOverride( index, value );
	}
}
