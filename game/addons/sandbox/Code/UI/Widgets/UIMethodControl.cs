using Sandbox.UI;

namespace Sandbox;

/// <summary>
/// Edits a button method through the standard property control registry.
/// </summary>
[CustomEditor( ForMethod = true, WithAllAttributes = [typeof( ButtonAttribute )] )]
public class UIMethodControl : BaseControl
{
	/// <summary>
	/// The button supplies its own title.
	/// </summary>
	public override bool IncludeLabel => false;

	/// <summary>
	/// Creates the button bound to the selected method.
	/// </summary>
	public override void Rebuild()
	{
		DeleteChildren( true );

		if ( Property is null )
		{
			return;
		}

		var button = AddChild( new UIButton { Method = Property } );
		var isHeader = Property.HasAttribute<HeaderButtonAttribute>();
		SetClass( "header-method", isHeader );

		if ( isHeader )
		{
			button.AddClass( "header-button" );
			button.MakeIconOnly();
		}
	}
}
