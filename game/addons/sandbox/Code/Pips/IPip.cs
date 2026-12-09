/// <summary>
/// Gives a component its own selectable pip, even without a collider.
/// Register with <see cref="PipRegistry"/> while the component is enabled.
/// </summary>
public interface IPip
{
	/// <summary>
	/// Whether the component currently wants its pip shown.
	/// </summary>
	bool ShowPip => true;

	/// <summary>
	/// Material icon name to show. Null uses the component type's <see cref="IconAttribute"/>.
	/// </summary>
	string PipIcon => null;
}

/// <summary>
/// Every live <see cref="IPip"/>, so the inspect menu doesn't have to search the scene for them.
/// </summary>
public static class PipRegistry
{
	private static readonly HashSet<Component> _all = new();

	/// <summary>
	/// Registers an enabled component that implements <see cref="IPip"/>.
	/// </summary>
	public static void Register( Component component )
	{
		if ( component is IPip )
			_all.Add( component );
	}

	/// <summary>
	/// Removes a component from the registry when it is disabled.
	/// </summary>
	public static void Unregister( Component component ) => _all.Remove( component );

	/// <summary>
	/// The registered pips in this scene that want an icon shown.
	/// </summary>
	public static IEnumerable<Component> GetVisible( Scene scene )
	{
		_all.RemoveWhere( x => !x.IsValid() );

		foreach ( var component in _all )
		{
			if ( component.Scene != scene ) continue;
			if ( component is IPip { ShowPip: true } )
				yield return component;
		}
	}
}
