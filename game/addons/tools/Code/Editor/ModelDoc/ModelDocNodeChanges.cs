using Sandbox;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Editor.ModelDoc;

internal static class ModelDocNodeChanges
{
	// Sheet controls follow plain values on their own; lists, objects and custom-edited members need a rebuild
	public static bool OnlyPlainValuesChanged( Kv3ObjectValue before, Kv3ObjectValue after, IReadOnlyCollection<string> customMembers )
	{
		if ( before is null || after is null )
			return false;

		var names = before.Members.Select( x => x.Name ).Concat( after.Members.Select( x => x.Name ) ).Distinct( StringComparer.Ordinal );
		foreach ( var name in names )
		{
			if ( name == "children" )
				continue;

			var a = before.Find( name )?.Value;
			var b = after.Find( name )?.Value;
			if ( a is not null && b is not null && a.SemanticEquals( b ) )
				continue;

			if ( name == "_class" || customMembers?.Contains( name ) == true || !IsPlain( a ) || !IsPlain( b ) )
				return false;
		}

		return true;
	}

	private static bool IsPlain( Kv3Value value ) => value is null or not (Kv3ArrayValue or Kv3ObjectValue);
}
