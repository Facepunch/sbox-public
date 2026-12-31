namespace Editor;

public partial class ComboBox
{
	/// <summary>
	/// Remember what's selected under this name, and select what was the last time.
	/// </summary>
	public string StateCookie
	{
		get;
		set
		{
			if ( field == value ) return;
			field = value;

			RestoreFromStateCookie();
		}
	}

	public virtual void RestoreFromStateCookie()
	{
		if ( string.IsNullOrWhiteSpace( StateCookie ) )
			return;

		var state = EditorCookie.GetString( $"ComboBox.{StateCookie}.State", null );
		if ( state == null ) return;

		if ( FindIndex( state ) is { } index ) SetIndex( index );
	}

	public virtual void SaveToStateCookie()
	{
		if ( string.IsNullOrWhiteSpace( StateCookie ) )
			return;

		EditorCookie.SetString( $"ComboBox.{StateCookie}.State", CurrentText );
	}
}
