using Microsoft.AspNetCore.Components;
using Sandbox.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static Sandbox.Internal.GlobalGameNamespace;


namespace Sandbox.UI
{
	/// <summary>
	/// A button that opens a <see cref="Popup"/> panel.
	/// Useless on its own - you need to implement Open
	/// </summary>
	public abstract class PopupButton : Button
	{
		/// <summary>
		/// The opened <see cref="UI.Popup"/>.
		/// </summary>
		protected Popup Popup;

		/// <summary>
		/// Whether the popup is showing.
		/// </summary>
		protected bool IsOpen => Popup.IsValid() && !Popup.IsDeleting;

		public PopupButton()
		{
			AddClass( "popupbutton" );
		}

		protected override void OnClick( MousePanelEvent e )
		{
			base.OnClick( e );

			if ( IsOpen )
			{
				Popup.Delete();
				return;
			}

			Open();
		}

		/// <summary>
		/// Open a popup. You should set <see cref="Popup"/> here.
		/// </summary>
		public abstract void Open();

		public override void Tick()
		{
			base.Tick();

			SetClass( "open", IsOpen );
			SetClass( "active", IsOpen );

			if ( Popup.IsValid() )
			{
				Popup.Style.Width = Box.Rect.Width * ScaleFromScreen;
			}
		}
	}
}
