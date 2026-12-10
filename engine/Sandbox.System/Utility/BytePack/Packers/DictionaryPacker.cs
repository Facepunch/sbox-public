using System.Collections;

namespace Sandbox;

internal partial class BytePack
{
	class DictionaryPacker : Packer
	{
		internal override Identifier Header => Identifier.Dictionary;

		public override void Write( ref ByteStream bs, object obj )
		{
			if ( obj is not IDictionary dict ) throw new NotSupportedException();

			var kt = obj.GetType().GenericTypeArguments[0];
			var vt = obj.GetType().GenericTypeArguments[1];

			var kh = GetHandlerFor( kt );
			var vh = GetHandlerFor( vt );

			bs.Write( dict.Count );
			kh.WriteTypeIdentifier( ref bs, kt );
			vh.WriteTypeIdentifier( ref bs, vt );

			foreach ( DictionaryEntry de in dict )
			{
				kh.Write( ref bs, de.Key );
				vh.Write( ref bs, de.Value );
			}
		}

		public override object Read( ref ByteStream bs, int depth ) => Read( ref bs, depth, null );

		internal override object Read( ref ByteStream bs, int depth, Type declared )
		{
			var len = ReadCount( ref bs );
			var keyHandler = GetHandlerFor( ref bs );
			var valueHandler = GetHandlerFor( ref bs );

			// Keys and values have no header of their own, these handlers read them all
			var arguments = DeclaredArguments( declared, typeof( Dictionary<,> ) );
			keyHandler.AssertDeclared( arguments?[0] );
			valueHandler.AssertDeclared( arguments?[1] );

			var dict = (IDictionary)Activator.CreateInstance( typeof( Dictionary<,> ).MakeGenericType( keyHandler.TargetType, valueHandler.TargetType ) );

			for ( int i = 0; i < len; i++ )
			{
				var position = bs.Position;
				var k = keyHandler.Read( ref bs, depth + 1, arguments?[0] );
				var v = valueHandler.Read( ref bs, depth + 1, arguments?[1] );
				AssertAdvanced( ref bs, position );
				dict.Add( k, v );
			}


			return dict;
		}
	}

}
