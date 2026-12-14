using Microsoft.AspNetCore.Components;
using Sandbox.Diagnostics;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using static Sandbox.Internal.GlobalGameNamespace;

using Sandbox.UI.Construct;

namespace Sandbox.UI
{
	/// <summary>
	/// A UI control which provides multiple options via a dropdown box.
	/// </summary>
	[Library( "select" ), Alias( "dropdown" )]
	[StyleSheet.Inline( "dropdown", Styles )]
	public class DropDown : PopupButton
	{
		const string Styles = """
			.dropdown
			{
				gap: 2px;
				flex-grow: 1;
				cursor: pointer;

				// Reads like a text box - icon then text from the left, chevron on the right
				flex-direction: row;
				justify-content: flex-start;
				align-items: center;
				padding: 0px 12px;

				.button-right-column
				{
					flex-grow: 1;
					flex-direction: row;
					align-items: center;
				}
			}

			.button.popupbutton.dropdown
			{
				cursor: pointer;
				transition: all .1s ease-out;
				position: relative;

				> .dropdown_indicator
				{
					position: absolute;
					right: 8px;
				}

				&.open
				{
					border-bottom-left-radius: 1px;
					border-bottom-right-radius: 1px;
					transition: border-radius 0.2s ease-out;
				}
			}

			select
			{
				min-height: 40px;

				> option
				{
					display: none;
				}
			}
			""";

		/// <summary>
		/// The icon of an arrow pointing down on the right of the element.
		/// </summary>
		protected IconPanel DropdownIndicator;

		/// <summary>
		/// Called when the value has been changed,
		/// </summary>
		[Parameter] public System.Action<string> ValueChanged { get; set; }

		/// <summary>
		/// Builds the options just before opening. If Options is also set, it only runs then, so it can build expensive lists. Without Options it also runs when parameters change, so the current value has a label.
		/// </summary>
		[Parameter] public System.Func<List<Option>> BuildOptions { get; set; }

		/// <summary>
		/// Whether option titles are localization tokens. Disable for literal user-entered names.
		/// </summary>
		[Parameter]
		public bool Tokenize
		{
			get => TextLabel.Tokenize;
			set
			{
				if ( TextLabel.Tokenize == value ) return;

				TextLabel.Tokenize = value;
				TextLabel.Text = "";
				UpdateLabel();
			}
		}

		/// <summary>
		/// Additional CSS classes applied to the popup list.
		/// </summary>
		[Parameter] public string PopupClass { get; set; }

		private List<Option> _options = new();

		/// <summary>
		/// Options came from the caller or option children, not from BuildOptions.
		/// </summary>
		bool _hasCallerOptions;

		/// <summary>
		/// The options to show on click. You can edit these directly via this property. With BuildOptions, these label the current value until the list opens.
		/// </summary>
		[Parameter]
		public List<Option> Options
		{
			get => _options;
			set
			{
				_hasCallerOptions = value is { Count: > 0 };
				SetOptions( value );
			}
		}

		Option selected;

		object _value;
		int _valueHash;

		/// <summary>
		/// The current string value. This is useful to have if Selected is null.
		/// </summary>
		[Parameter]
		public override object Value
		{
			get => _value;
			set
			{
				if ( _valueHash == HashCode.Combine( value ) ) return;

				_valueHash = HashCode.Combine( value );
				_value = value;

				if ( _value != null && Options.Count == 0 )
				{
					PopulateOptionsFromType( _value.GetType() );
				}

				Select( _value?.ToString(), false );
			}
		}

		/// <summary>
		/// The currently selected option.
		/// </summary>
		public Option Selected
		{
			get => selected;
			set
			{
				if ( selected == value ) return;

				selected = value;

				if ( selected != null )
				{
					// The popup's options may have changed since it opened. Keep the clicked option.
					_value = selected.Value;
					_valueHash = HashCode.Combine( _value );
					Icon = selected.Icon;
					UpdateLabel();

					NotifySelection();
				}
			}
		}

		public DropDown()
		{
			AddClass( "dropdown" );
			DropdownIndicator = Add.Icon( "expand_more", "dropdown_indicator" );
			AcceptsFocus = true;
		}

		public DropDown( Panel parent ) : this()
		{
			Parent = parent;
		}

		void UpdateLabel()
		{
			Text = selected?.Title;
			TextLabel.Style.FontFamily = selected?.FontFamily;
		}

		void SetOptions( List<Option> options )
		{
			_options = options ?? new();

			// Re-select current value to update display text with new options
			Select( _value?.ToString(), false );
		}

		/// <summary>
		/// Reports an explicit choice, including reapplying the current preset or a mixed selection's displayed value.
		/// </summary>
		void NotifySelection()
		{
			ValueChanged?.Invoke( $"{selected.Value}" );
			CreateEvent( "onchange" );
			CreateValueEvent( "value", selected?.Value );
		}

		/// <inheritdoc/>
		public override void Tick()
		{
			base.Tick();
			DropdownIndicator.Text = IsOpen ? "expand_less" : "expand_more";
		}

		protected override void OnEscape( PanelEvent e )
		{
			if ( Popup != null )
			{
				Popup.Delete();
				e.StopPropagation();
			}
		}

		/// <summary>
		/// Given the type, populate options. This is useful if you're an enum type.
		/// </summary>
		private void PopulateOptionsFromType( Type type )
		{
			if ( type == typeof( bool ) )
			{
				Options.Add( new Option( "True", true ) );
				Options.Add( new Option( "False", false ) );
				return;
			}

			if ( type.IsEnum )
			{
				foreach ( var item in Sandbox.Engine.GlobalContext.Current.TypeLibrary.GetEnumDescription( type ) )
				{
					Options.Add( new Option( item.Title, item.Icon, item.ObjectValue ) );
				}

				return;
			}

			//Log.Info( $"Dropdown Type: {type}" );
		}

		/// <summary>
		/// Open the dropdown.
		/// </summary>
		public override void Open()
		{
			if ( Disabled || IsOpen ) return;

			Popup = new Popup( this, Popup.PositionMode.BelowStretch, 0.0f );
			Popup.CloseWhenParentIsHidden = true;
			Popup.AddClass( "flat-top" );
			Popup.AddClass( "dropdown-popup" );
			if ( !string.IsNullOrWhiteSpace( PopupClass ) ) Popup.AddClass( PopupClass );

			if ( BuildOptions != null )
			{
				SetOptions( BuildOptions.Invoke() );
			}

			foreach ( var option in Options )
			{
				var row = (Button)Popup.AddOption( null, option.Icon, () => Select( option ) );
				row.TextLabel.Tokenize = Tokenize;
				row.TextLabel.Style.FontFamily = option.FontFamily;
				row.Text = option.Title;
				row.Active = Selected is not null && Equals( option.Value, Selected.Value );
			}
		}

		/// <summary>
		/// Select an option.
		/// </summary>
		protected virtual void Select( Option option, bool triggerChange = true )
		{
			// Property assignment stays idempotent, but clicking the current option is still an explicit choice.
			if ( triggerChange && option is not null && option == selected )
			{
				NotifySelection();
				return;
			}

			if ( !triggerChange )
			{
				selected = option;

				if ( option != null )
				{
					Value = option.Value;
				}

				Icon = option?.Icon;
				UpdateLabel();
			}
			else
			{
				Selected = option;
			}
		}

		/// <summary>
		/// Select an option by value string.
		/// </summary>
		protected virtual void Select( string value, bool triggerChange = true )
		{
			Select( Options.FirstOrDefault( x => IsOptionMatch( x, value ) ), triggerChange );
		}

		private bool IsOptionMatch( Option option, string value )
		{
			if ( option.Value == null || (option.Value is string stringValue && string.IsNullOrEmpty( stringValue )) )
				return string.IsNullOrEmpty( value );

			return string.Equals( option.Value?.ToString(), value, StringComparison.OrdinalIgnoreCase );
		}

		protected override void OnParametersSet()
		{
			// Only clear if we have some options to populate
			if ( Children.Any( x => x.ElementName.Equals( "option", StringComparison.OrdinalIgnoreCase ) ) )
			{
				Options.Clear();
				_hasCallerOptions = true;
			}

			foreach ( var child in Children )
			{
				if ( child.ElementName.Equals( "option", StringComparison.OrdinalIgnoreCase ) )
				{
					var o = new Option();
					o.Title = string.Join( "", child.Descendants.OfType<Label>().Select( x => x.Text ) );
					o.Value = child.GetAttribute( "value", o.Title );
					o.Icon = child.GetAttribute( "icon", null );

					Options.Add( o );
				}
			}

			// Caller options label the value until the popup opens.
			if ( BuildOptions is not null && !_hasCallerOptions )
			{
				SetOptions( BuildOptions.Invoke() );
			}

			if ( _value is not null )
			{
				Select( _value.ToString(), false );
			}
		}
	}
}
