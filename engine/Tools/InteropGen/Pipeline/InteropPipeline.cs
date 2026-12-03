using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Facepunch.InteropGen.Parsers;

namespace Facepunch.InteropGen;

/// <summary>
/// Turns a .def file into a fully-resolved <see cref="Definition"/>:
/// parse → resolve types → sort → mangle → hash.
/// </summary>
internal sealed class InteropPipeline
{
	private readonly Dictionary<string, Definition> completed = new( OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal );

	/// <summary>
	/// Resolve a definition once per manifest. A null entry marks a dependency on the current stack.
	/// Writers only read completed definitions and can emit different roots in parallel.
	/// </summary>
	internal Definition Build( string filename )
	{
		filename = Path.GetFullPath( filename );
		lock ( completed )
		{
			if ( completed.TryGetValue( filename, out var definition ) )
				return definition ?? throw new InvalidDataException( $"Cyclic definition dependency at {filename}" );

			completed.Add( filename, null );
			try
			{
				return completed[filename] = BuildDefinition( filename );
			}
			catch
			{
				completed.Remove( filename );
				throw;
			}
		}
	}

	private Definition BuildDefinition( string filename )
	{
		string text = File.ReadAllText( filename );

		Definition d = new()
		{
			Filename = Path.GetFileName( filename ),
			Root = new DirectoryInfo( Path.GetDirectoryName( filename ) )
		};

		Parse( d, text );
		TypeResolver.Resolve( d );
		Sort( d );
		new Mangler().Mangle( d.Classes );
		d.Hash = ComputeBindingHash( d );

		return d;
	}

	private void Parse( Definition d, string text )
	{
		d.FullText = "";
		new GlobalParser( this ).Parse( d, text, Path.Combine( d.Root.FullName, d.Filename ) );
	}

	private static void Sort( Definition d )
	{
		d.Structs = d.Structs.OrderBy( x => x.NativeName, StringComparer.Ordinal ).ToList();
		d.Classes = d.Classes.OrderBy( x => x.NativeNameWithNamespace, StringComparer.Ordinal ).ToList();
	}

	private static int ComputeBindingHash( Definition definition )
	{
		var layout = new StringBuilder( definition.FullText );
		var skip = new SkipPolicy( definition );

		void AppendType( Arg arg, Dir managed, Dir native )
		{
			layout.Append( '|' ).Append( arg.DelegateType( Side.Managed, managed ) )
				.Append( '/' ).Append( arg.DelegateType( Side.Native, native ) );
		}

		void AppendFunction( Class owner, Function function, Dir managedArgs, Dir nativeArgs )
		{
			layout.Append( function.MangledName );
			foreach ( var arg in owner.SelfArg( false, function.Static ).Concat( function.Parameters ) )
			{
				AppendType( arg, managedArgs, nativeArgs );
			}

			layout.Append( "->" );
			AppendType( function.Return, Dir.Incoming, Dir.Outgoing );
		}

		foreach ( var slot in NativeExportTable.Slots( definition, skip ) )
		{
			layout.Append( '\n' ).Append( slot.Kind ).Append( '|' ).Append( slot.Class?.NativeNameWithNamespace ).Append( '|' );
			if ( slot.Function is { } function )
			{
				AppendFunction( slot.Class, function, Dir.Outgoing, Dir.Incoming );
			}
			else if ( slot.Variable is { } variable )
			{
				layout.Append( variable.MangledName ).Append( '|' ).Append( variable.Static );
				bool getter = slot.Kind == NativeSlotKind.VariableGet;
				AppendType( variable.Return, getter ? Dir.Incoming : Dir.Outgoing, getter ? Dir.Outgoing : Dir.Incoming );
			}
			else
			{
				layout.Append( slot.BaseClass?.NativeNameWithNamespace );
			}
		}

		foreach ( var owner in definition.ManagedClasses.Where( c => !skip.ShouldSkip( c ) ) )
		{
			foreach ( var function in owner.Functions )
			{
				layout.Append( "\ncallback|" );
				AppendFunction( owner, function, Dir.Incoming, Dir.Outgoing );
			}
		}

		foreach ( var type in definition.Structs.Where( s => !skip.ShouldSkip( s ) ) )
		{
			layout.Append( "\nsize|" ).Append( type.ManagedNameWithNamespace ).Append( '|' ).Append( type.NativeNameWithNamespace );
		}

		byte[] hash = SHA256.HashData( Encoding.UTF8.GetBytes( layout.ToString() ) );
		return BinaryPrimitives.ReadInt32LittleEndian( hash );
	}
}
