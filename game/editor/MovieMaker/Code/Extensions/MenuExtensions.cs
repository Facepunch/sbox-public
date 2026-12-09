namespace Editor.MovieMaker;

#nullable enable

public static class MenuExtensions
{
	extension( Menu menu )
	{
		public Widget? TryAddValueEdit<T>( string title, Func<T> get, Action<T> set, Attribute[]? attribs = null )
		{
			var selectedValue = get();

			var property = TypeLibrary.CreateProperty( title, () => selectedValue, value =>
			{
				selectedValue = value;
				set( value );
			}, attribs ?? [] );

			try
			{
				var control = ControlSheet.CreateRow( property );

				if ( control is null ) return null;

				control.MaximumWidth = 320f;

				((GridLayout)control.Layout).SetMinimumColumnWidth( 2, 80 );

				menu.AddWidget( control );

				return control;
			}
			catch ( Exception ex )
			{
				Log.Warning( ex );
				return null;
			}
		}
	}
}
