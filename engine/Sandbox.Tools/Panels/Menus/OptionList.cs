using System;

namespace Editor;

/// <summary>
/// The options something shows, in order. An option can be in more than one of these, and leaves them when it's destroyed.
/// </summary>
internal sealed class OptionList( Action changed )
{
	readonly List<Option> _options = new();

	public int Count => _options.Count;
	public Option this[int index] => _options[index];

	public List<Option>.Enumerator GetEnumerator() => _options.GetEnumerator();

	public int IndexOf( Option option ) => _options.IndexOf( option );
	public bool Contains( Option option ) => _options.Contains( option );

	public void Add( Option option ) => Insert( Count, option );

	/// <summary>
	/// Put an option somewhere, or move it there.
	/// </summary>
	public void Insert( int index, Option option )
	{
		var old = _options.IndexOf( option );
		if ( old >= 0 )
		{
			_options.RemoveAt( old );
			if ( old < index ) index--;
		}
		else
		{
			option.Changed += OnOptionChanged;
		}

		_options.Insert( Math.Clamp( index, 0, _options.Count ), option );
		changed();
	}

	public bool Remove( Option option )
	{
		if ( !_options.Remove( option ) ) return false;

		option.Changed -= OnOptionChanged;
		changed();
		return true;
	}

	public void Clear()
	{
		foreach ( var option in _options ) option.Changed -= OnOptionChanged;
		_options.Clear();
		changed();
	}

	void OnOptionChanged( Option option )
	{
		if ( option.IsValid ) changed();
		else Remove( option );
	}
}
