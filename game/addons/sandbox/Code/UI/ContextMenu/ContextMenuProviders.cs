/// <summary>
/// Discovers menu contributors and builds their options in a stable order.
/// </summary>
internal static class ContextMenuProviders
{
	private delegate void Provider( ContextMenuBuilder menu );

	/// <summary>
	/// Builds a fresh menu. A failed provider's partial contribution is discarded.
	/// </summary>
	internal static Sandbox.UI.Menu Build( GameObject target )
	{
		var menu = new Sandbox.UI.Menu();
		if ( !target.IsValid() ) return menu;

		foreach ( var provider in FindProviders() )
		{
			var firstOption = menu.Options.Count;
			try
			{
				provider.Build( new ContextMenuBuilder( target, menu ) );
			}
			catch ( Exception exception )
			{
				// Providers append directly so successful builds need no temporary UI trees.
				while ( menu.Options.Count > firstOption )
				{
					var option = menu.Options[menu.Options.Count - 1];
					menu.Remove( option );
					option.Delete( true );
				}

				Log.Warning( $"Context menu provider {provider.Name} failed: {exception}" );
			}
		}

		Prune( menu );
		return menu;
	}

	/// <summary>
	/// Binds every <see cref="ContextMenuAttribute"/> method, in menu order. Runs each time a menu opens, so hotloaded providers are always current.
	/// </summary>
	private static List<(string Name, Provider Build)> FindProviders()
	{
		var providers = new List<(string Name, Provider Build)>();
		var methods = Game.TypeLibrary.GetMethodsWithAttribute<ContextMenuAttribute>( onlyStatic: false );

		foreach ( var (method, attribute) in methods.OrderBy( x => x.Attribute.Order )
			.ThenBy( x => x.Method.DeclaringType.FullName, StringComparer.Ordinal )
			.ThenBy( x => x.Method.Name, StringComparer.Ordinal ) )
		{
			var name = $"{method.DeclaringType.FullName}.{method.Name}";
			try
			{
				if ( !method.IsStatic || method.ReturnType != typeof( void ) || method.Parameters.Length != 1
					|| method.Parameters[0].ParameterType != typeof( ContextMenuBuilder ) )
				{
					throw new InvalidOperationException( "Expected static void Method(ContextMenuBuilder menu)." );
				}

				// Invoke(object[]) cannot box a ref struct; bind a typed delegate instead.
				providers.Add( (name, method.CreateDelegate<Provider>()) );
			}
			catch ( Exception exception )
			{
				Log.Warning( $"Invalid context menu provider {name}: {exception.Message}" );
			}
		}

		return providers;
	}

	private static void Prune( Sandbox.UI.Menu menu )
	{
		var previousWasSeparator = true;
		for ( var index = 0; index < menu.Options.Count; )
		{
			var option = menu.Options[index];
			Prune( option );
			var empty = !option.IsSeparator && !option.HasOptions && option.Clicked is null && option.Toggled is null;
			if ( empty || (option.IsSeparator && previousWasSeparator) )
			{
				menu.Remove( option );
				option.Delete( true );
				continue;
			}

			previousWasSeparator = option.IsSeparator;
			index++;
		}

		if ( menu.Options.Count > 0 && menu.Options[menu.Options.Count - 1] is { IsSeparator: true } trailing )
		{
			menu.Remove( trailing );
			trailing.Delete( true );
		}
	}
}
