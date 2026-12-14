global using Sandbox.Diagnostics;
global using System;
global using System.Collections.Generic;
global using System.Diagnostics;
global using System.Linq;
global using System.Text;
global using System.Threading.Tasks;
global using static Sandbox.Internal.GlobalSystemNamespace;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo( "Sandbox.Test.Unit" )]
[assembly: InternalsVisibleTo( "Sandbox.Desktop.Test" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.Engine" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.NetSim" )]
[assembly: InternalsVisibleTo( "Sandbox.Test.Integration" )]
[assembly: InternalsVisibleTo( "Sandbox.Tools" )]
[assembly: InternalsVisibleTo( "Sandbox.Menu" )]
[assembly: InternalsVisibleTo( "Sandbox.GameInstance" )]
[assembly: InternalsVisibleTo( "Sandbox.Engine" )]
[assembly: InternalsVisibleTo( "Sandbox.Graphics" )]
[assembly: InternalsVisibleTo( "Sandbox.Compiling" )]
[assembly: InternalsVisibleTo( "Sandbox.AppSystem" )]
[assembly: InternalsVisibleTo( "sbox-launcher" )]
[assembly: InternalsVisibleTo( "Sandbox.Mounting" )]

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo( "Sandbox.UI" )]

[assembly: InternalsVisibleTo( "Sandbox.Projects" )]

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo( "Sandbox.Desktop" )]
