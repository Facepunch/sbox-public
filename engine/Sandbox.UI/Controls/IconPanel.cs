using Microsoft.AspNetCore.Components;
using Sandbox.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;


namespace Sandbox.UI
{
	/// <summary>
	/// A panel containing an icon, typically a <a href="https://fonts.google.com/icons?icon.set=Material+Icons">material icon</a>.
	/// </summary>
	[Library( "IconPanel" ), Alias( "icon", "i" )]
	[StyleSheet.Inline( "iconpanel", Styles )]
	public class IconPanel : Label
	{
		const string Styles = """
			IconPanel
			{
				font-family: Material Symbols Outlined;
				text-transform: none;
				letter-spacing: 0px;
			}
			""";

		public IconPanel()
		{
			AddClass( "iconpanel" );
		}

		public override string Text
		{
			get => base.Text;
			set
			{
				// Only text with a scheme can be a URL: Uri.TryCreate makes an exception for every icon name it turns down, and
				// headers set their icon every frame
				if ( value is not null && value.Contains( ':' ) && Uri.TryCreate( value, UriKind.Absolute, out _ ) )
				{
					Style.SetBackgroundImage( value );
					base.Text = "";
					return;
				}

				Style.BackgroundImage = null;
				base.Text = value;
			}
		}

		public IconPanel( string icon, string classes = null ) : base()
		{
			Text = icon;
			AddClass( classes );
		}
	}

	namespace Construct
	{
		public static class IconPanelConstructor
		{
			/// <summary>
			/// Create and return an icon (panel) with given icon and optionally given CSS classes.
			/// </summary>
			public static IconPanel Icon( this PanelCreator self, string icon, string classes = null )
			{
				var control = self.panel.AddChild<IconPanel>();

				if ( icon != null )
					control.Text = icon;

				if ( classes != null )
					control.AddClass( classes );

				return control;
			}
		}
	}

}
