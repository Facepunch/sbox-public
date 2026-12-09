using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// A string property marked [FontName], picked from <see cref="GameFonts"/>. Each one is shown in its own font.
/// </summary>
[CustomEditor( typeof( string ), WithAllAttributes = [typeof( FontNameAttribute )] )]
public class UIFontControl : BaseControl
{
	DropDown _dropdown;

	/// <summary>
	/// Applies the chosen font to every selected target.
	/// </summary>
	public override bool SupportsMultiEdit => true;

	/// <summary>
	/// Builds the font dropdown for the bound property.
	/// </summary>
	public override void Rebuild()
	{
		DeleteChildren( true );

		if ( Property is null )
		{
			return;
		}

		_dropdown = AddChild<DropDown>( "menu-control inspector-field" );
		_dropdown.Tokenize = false;
		_dropdown.Options = GameFonts.Families.Select( x => new Option( x, x ) { FontFamily = x } ).ToList();
		_dropdown.Value = Property.GetValue<string>();
		_dropdown.ValueChanged = value => Property.SetValue( value );
	}

	/// <summary>
	/// Reflects font changes made outside the dropdown.
	/// </summary>
	public override void Tick()
	{
		base.Tick();

		if ( Property is null || !_dropdown.IsValid() )
		{
			return;
		}

		_dropdown.Value = Property.GetValue<string>();
	}
}
