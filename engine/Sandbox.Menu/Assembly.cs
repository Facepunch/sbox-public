global using System.Collections.Generic;
global using System.Linq;
global using System.Threading;
global using System.Threading.Tasks;
global using static Sandbox.Internal.GlobalGameNamespace;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo( "Sandbox.AppSystem" )]
[assembly: TypeForwardedTo( typeof( Sandbox.WorkshopChangeNote ) )]
[assembly: TypeForwardedTo( typeof( Sandbox.WorkshopChangeNotes ) )]

[assembly: TasksPersistOnContextReset]
