using System;
using System.Linq;
using System.Collections.Generic;

namespace Facepunch.InteropGen;

/// <summary>
/// Resolves a parsed <see cref="Definition"/>: links base classes, pulls inherited functions down,
/// and converts every <see cref="ArgUnknown"/> into a concrete <see cref="Arg"/> by looking the type
/// up among the known classes / structs / function pointers / delegates.
/// </summary>
internal static class TypeResolver
{
	public static void Resolve( Definition d )
	{
		foreach ( Class c in d.Classes )
		{
			//
			// This class has a baseclass, find the actual class and set it.
			//
			if ( !string.IsNullOrWhiteSpace( c.BaseClassName ) )
			{
				c.BaseClass = d.Classes.FirstOrDefault( x => x.ManagedNameWithNamespace == c.BaseClassName );

				c.BaseClass ??= d.Classes.SingleOrDefault( x => x.ManagedName == c.BaseClassName );

				if ( c.BaseClass == null )
				{
					throw new Exception( $"{c.ManagedNameWithNamespace} has unknown baseclass: {c.BaseClassName}" );
				}
			}
		}

		foreach ( Class c in d.Classes )
		{
			//
			// Fix the functions up
			//
			foreach ( Function f in c.Functions )
			{
				try
				{
					f.Return = c.Native ? ResolveNativeReturn( d, f.Return ) : ResolveArg( d, f.Return );

					for ( int i = 0; i < f.Parameters.Length; i++ )
					{
						var parameter = ResolveArg( d, f.Parameters[i] );
						f.Parameters[i] = (c.Native, parameter) switch
						{
							(true, ArgFlagsWrapper { Base: ArgString text } ) when text.GetType() == typeof( ArgString ) && text.Flags is ["out"]
								=> new ArgSnapshotOutput( new ArgString { IsNativeReturn = true } ) { Name = parameter.Name },
							(true, ArgFlagsWrapper { Base: ArgString text } ) when text.GetType() == typeof( ArgString ) && text.HasFlag( "out" )
								=> throw new FormatException( $"Additional modifiers on out string {parameter.Name} are unsupported." ),
							(_, ArgFlagsWrapper { Base: ArgString or ArgQString } text ) when text.HasFlag( "out" )
								=> throw new FormatException( $"Use a native out string for output parameter {parameter.Name}." ),
							(true, ArgArray { Base: var element } ) when element.Flags is ["out"] && element is ArgScalar or ArgDefinedStruct { Type.IsPointer: false }
								=> new ArgSnapshotOutput( new ArgArrayReturn( element ) ) { Name = parameter.Name },
							(true, ArgArray { Base: ArgScalar { ManagedType: "byte", Flags: null } } ) => new ArgSpanInput( "byte" ) { Name = parameter.Name },
							(true, ArgArray { Base: ArgQPointF point } ) when point.GetType() == typeof( ArgQPointF ) && point.Flags == null
								=> new ArgSpanInput( "Vector2", "WidgetUtil::ToQPolygonF" ) { Name = parameter.Name },
							(_, ArgArray { Base.Flags: not null } ) => throw new FormatException( $"Unsupported modifiers on array {parameter.Name}." ),
							_ => parameter
						};
					}
				}
				catch ( System.Exception e )
				{
					Log.Warning( $"[{e.Message}] in {c.ManagedNameWithNamespace}.{f.Name}" );
					throw new FormatException( $"{f.Location}: {c.ManagedNameWithNamespace}.{f.Name}: {e.Message}", e );
				}
			}

			//
			// Fix the variables up
			//
			foreach ( Variable v in c.Variables )
			{
				try
				{
					v.Return = c.Native ? ResolveNativeReturn( d, v.Return, field: true ) : ResolveArg( d, v.Return );
				}
				catch ( System.Exception e )
				{
					Log.Warning( $"[{e.Message}] in {c.ManagedNameWithNamespace}.{v.Name}" );
					throw new FormatException( $"{v.Location}: {c.ManagedNameWithNamespace}.{v.Name}: {e.Message}", e );
				}
			}
		}

		// Resolve declared members once, then flatten each parent before its children.
		var resolved = new HashSet<Class>();
		var resolving = new HashSet<Class>();

		void Inherit( Class c )
		{
			if ( !resolved.Add( c ) )
			{
				if ( resolving.Contains( c ) )
					throw new InvalidOperationException( $"Cyclic base class at {c.ManagedNameWithNamespace}" );

				return;
			}

			resolving.Add( c );
			if ( c.BaseClass is { } parent )
			{
				Inherit( parent );
				c.ClassDepth = parent.ClassDepth + 1;
				c.Functions.AddRange( parent.Functions.Where( f => !f.Static ).Select( f => f.Copy() ) );
			}

			resolving.Remove( c );
		}

		foreach ( Class c in d.Classes )
			Inherit( c );

		foreach ( Class c in d.NativeClasses )
		{
			if ( c.HasAttribute( "SharedDataPointer" ) && !c.Functions.Any( f => f.Name == "Dispose" ) )
			{
				throw new FormatException( $"[SharedDataPointer] class {c.ManagedNameWithNamespace} must declare a Dispose() method." );
			}
		}
	}

	private static Arg ResolveNativeReturn( Definition d, Arg arg, bool field = false )
	{
		if ( !field && arg is ArgArray { Base: ArgScalar { ManagedType: "byte" or "ulong" } } array )
		{
			return new ArgArrayReturn( array.Base ) { Name = arg.Name };
		}

		var element = arg is ArgFlagsWrapper wrapper ? wrapper.Base : arg;
		if ( element is ArgQString )
		{
			arg = arg.Wrap( new ArgString { Name = arg.Name, Flags = arg.Flags, IsNativeReturn = true } );
		}
		else if ( element.GetType() == typeof( ArgString ) )
		{
			((ArgString)element).IsNativeReturn = true;
		}

		return ResolveArg( d, arg );
	}

	private static Arg ResolveArg( Definition d, Arg arg )
	{
		if ( arg is not ArgUnknown au )
		{
			return arg;
		}

		// A class is wrapped differently depending on whether it lives natively or in managed.
		Arg AsClass( Class c )
		{
			if ( c == null )
			{
				return null;
			}

			return c.Native ? ClassArgument( au, c ) : au.Wrap( new ArgManagedClass( c, au.Name, au.Flags ) );
		}

		Arg AsStruct( Struct s )
		{
			if ( s?.IsEnum == true && au.Flags != null )
				throw new FormatException( $"Modifiers on enum {au.Type} are unsupported." );

			return s == null ? null : au.Wrap( s.IsEnum ? new ArgEnum( s, au.Name ) : new ArgDefinedStruct( s, au.Name, au.Flags ) );
		}

		// Resolve by full name first, then by short name, then delegates.
		return AsClass( d.Classes.SingleOrDefault( x => x.ManagedNameWithNamespace == au.Type ) )
			?? AsStruct( d.Structs.SingleOrDefault( x => x.ManagedNameWithNamespace == au.Type ) )
			?? AsStruct( d.Structs.SingleOrDefault( x => x.NativeNameWithNamespace == au.Type ) )
			?? AsClass( d.Classes.SingleOrDefault( x => x.ManagedName == au.Type ) )
			?? AsStruct( d.Structs.SingleOrDefault( x => x.ManagedName == au.Type || x.NativeName == au.Type ) )
			?? (d.Delegates.Contains( au.Type ) ? au.Wrap( new ArgDelegate( au.Type, au.Name, au.Flags ) )
				: throw new System.Exception( $"Unknown Type {au.Type}" ));
	}

	private static Arg ClassArgument( ArgUnknown au, Class c )
	{
		return c.HasAttribute( "SharedDataPointer" )
			? au.Wrap( new ArgSharedDataPointer( c, au.Name, au.Flags ) )
			: au.Wrap( new ArgDefinedClass( c, au.Name, au.Flags ) );
	}
}
