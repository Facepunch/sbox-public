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
	/// An option for a <see cref="DropDown"/> or <see cref="ButtonGroup"/>.
	/// </summary>
	public class Option
	{
		/// <summary>
		/// The user-friendly text to show.
		/// </summary>
		public string Title;

		/// <summary>
		/// Icon for this option.
		/// </summary>
		public string Icon;

		/// <summary>
		/// Optional font used to preview this option in a dropdown and its selected label.
		/// </summary>
		public string FontFamily;

		public string Subtitle;

		/// <summary>
		/// Tooltip for this option.
		/// </summary>
		public string Tooltip;

		/// <summary>
		/// The internal value for this option.
		/// </summary>
		public object Value;

		public Option()
		{

		}

		public Option( string title, object value )
		{
			Title = title;
			Value = value;
		}
		public Option( string title, string icon, object value )
		{
			Title = title;
			Icon = icon;
			Value = value;
		}
	}
}
