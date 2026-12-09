/// <summary>
/// Builds an object's context menu synchronously. Capture the target or component in click
/// callbacks, not this builder. Actions that change the world must validate access on the host.
/// </summary>
public readonly ref struct ContextMenuBuilder
{
	private readonly Sandbox.UI.Menu _menu;

	/// <summary>
	/// The clicked network root.
	/// </summary>
	public GameObject Target { get; }

	/// <summary>
	/// The target's scene, including the systems that can contribute options.
	/// </summary>
	public Scene Scene => Target.Scene;

	internal ContextMenuBuilder( GameObject target, Sandbox.UI.Menu menu )
	{
		Target = target;
		_menu = menu;
	}

	/// <summary>
	/// Adds an action. Text may be literal or a #phrase key. The returned row can be configured
	/// or captured by callbacks to update its state. Deleted targets cannot invoke the action.
	/// </summary>
	public Sandbox.UI.Menu AddOption( string text, Action action, string icon = null, bool enabled = true )
	{
		var target = Target;
		var option = _menu.AddOption( LocalizedText.Resolve( text ), icon, () =>
		{
			if ( target.IsValid() ) action();
		} );
		option.Enabled = enabled;
		return option;
	}

	/// <summary>
	/// Adds a checkbox whose callback receives the new value. Toggles stay open by default;
	/// set StaysOpen on the returned row to change that behavior.
	/// </summary>
	public Sandbox.UI.Menu AddToggle( string text, bool value, Action<bool> changed, string icon = null, bool enabled = true )
	{
		var target = Target;
		var option = _menu.AddOption( LocalizedText.Resolve( text ), state =>
		{
			if ( target.IsValid() ) changed( state );
		} );
		option.Icon = icon;
		option.Checked = value;
		option.Enabled = enabled;
		return option;
	}

	/// <summary>
	/// Adds a submenu to build immediately. Empty submenus are removed before opening.
	/// </summary>
	public ContextMenuBuilder AddSubmenu( string text, string icon = null )
	{
		return new ContextMenuBuilder( Target, _menu.AddMenu( LocalizedText.Resolve( text ), icon ) );
	}

	/// <summary>
	/// Adds a separator. Leading, trailing and repeated separators are removed before opening.
	/// </summary>
	public void AddSeparator() => _menu.AddSeparator();
}
