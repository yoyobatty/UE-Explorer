#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;

namespace NetCheck
{
    public enum Severity { Error, Warning, Hint }

    public class Finding
    {
        public string Rule, Message, Fix;
        public Severity Severity;
        public ScriptClass Class;
        public int Pos, Length;
        /// <summary>It's something that a replication block in this class can have in it.</summary>
        public bool CanReplicate = true;
        public int Line => Class.LineOf( Pos );
        /// <summary>What's wrong in a few words, for lists.</summary>
        public string Title => Titles.TryGetValue( Rule, out string title ) ? title : Rule;

        public static ICollection<string> Rules => Titles.Keys;

        private static readonly Dictionary<string, string> Titles = new Dictionary<string, string>
        {
            { "needs-replication", "clients never get this value" },
            { "needs-server-function", "the server never gets this change" },
            { "not-in-block", "isn't in a replication block" },
            { "call-does-nothing", "this call does nothing online" },
            { "lost-simulated", "lost its simulated, clients skip it" },
            { "exec-does-nothing", "does nothing online" },
            { "effect-only-on-server", "players don't see this effect" },
            { "no-game-on-clients", "clients have no Level.Game" },
            { "no-return-value", "the answer never comes back" },
            { "no-owner", "nobody owns this actor" },
            { "never-sent", "never gets sent" },
            { "wrong-way", "variables can't go to the server" },
            { "dynamic-array", "dynamic arrays never replicate" },
            { "needs-simulated", "gets sent, but the client skips it" },
            { "array-parameter", "arrays don't make it to the other side" },
            { "function-condition", "this condition doesn't work for functions" },
            { "no-netnotify", "never gets called without bNetNotify" },
            { "too-early", "clients don't have this value yet" },
            { "rounded-vector", "gets rounded to whole numbers" },
            { "struct-member", "changing one part doesn't send it" },
            { "zero-config", "clients miss it when it's 0 or False" },
            { "initial-only", "later changes never get sent" },
            { "not-an-actor", "only actors can replicate" },
            { "spawns-twice", "clients get two of these" },
            { "owner-misses-sound", "the player who owns it never hears this" },
            { "runs-twice", "clients do this twice" },
            { "counts-apart", "clients miss this change" },
            { "pawn-timer", "doesn't run on other players' pawns" },
            { "no-local-player", "a dedicated server has no local player" },
            { "not-in-packages", "clients don't download this package" },
            { "cut-chain", "stops the mutators after it" },
            { "missing-super", "skips what the parent class does" },
            { "slow-every-frame", "slow, and it runs every frame" },
            { "dead-exec", "the console never finds this" },
            { "endless-loop", "can hang the game" },
            { "default-value", "UCC reads this value wrong" }
        };

        /// <summary>Other places that matter, like where the server sets the variable.</summary>
        public List<(ScriptClass Class, int Pos, string Text)> Related = new List<(ScriptClass, int, string)>();
    }

    /// <summary>
    /// Finds code that works offline but not online: variables and functions that need replication, and
    /// replication that can't work. What the engine does is in AActor::ProcessRemoteFunction (UnScript.cpp).
    /// </summary>
    public partial class NetChecker
    {
        private class Access
        {
            public ScriptFunction In;
            public ScriptVar Var;
            public int Token;
            public bool IsRead, IsWrite, IsForeign;
            /// <summary>Writes Thing.X and not all of Thing.</summary>
            public bool IsMember;
            /// <summary>What's in front of the dot, like the Weapon in Weapon.Ammo.</summary>
            public Access Via;
        }

        private class Call
        {
            public ScriptFunction In, Target;
            public string Name;
            public ScriptClass On;
            public int Token;
            public bool IsForeign, IsSuper, UsesResult;
            public Access Via;
        }

        private readonly Func<string, string, ScriptClass> _Find;
        private readonly Dictionary<string, ScriptClass> _Classes = new Dictionary<string, ScriptClass>();
        private readonly Dictionary<string, Dictionary<string, ScriptVar>> _Structs = new Dictionary<string, Dictionary<string, ScriptVar>>();
        private readonly List<ScriptClass> _Loaded = new List<ScriptClass>();
        private readonly Dictionary<ScriptClass, Sides[]> _Sides = new Dictionary<ScriptClass, Sides[]>();
        private readonly Dictionary<ScriptClass, Sides[]> _Matters = new Dictionary<ScriptClass, Sides[]>();
        private readonly Dictionary<ScriptFunction, Sides> _Runs = new Dictionary<ScriptFunction, Sides>();
        private readonly List<Access> _Accesses = new List<Access>();
        private readonly List<Call> _Calls = new List<Call>();
        private readonly List<(ScriptFunction In, ScriptClass Class, int Token, bool HasOwner)> _Spawns = new List<(ScriptFunction, ScriptClass, int, bool)>();
        private readonly HashSet<ScriptClass> _SetsRemoteRole = new HashSet<ScriptClass>(), _SetsOwner = new HashSet<ScriptClass>();

        // Only clients (and whoever hosts a listen server) have these
        private static readonly string[] ClientFamilies = { "hud", "interaction", "guicomponent", "localmessage", "playerinput", "guicontroller", "console", "scoreboard", "fontinfo", "menu" };
        // The engine asks for these on clients only
        private static readonly HashSet<string> ClientEvents = new HashSet<string>
        {
            "renderoverlays", "postnetreceive", "vehiclestatereceived", "rendertexture", "postrender", "postrender2d", "prerender", "drawhud", "clienttrigger",
            "displaydebug", "playertick", "playerinput", "initinputsystem", "clientvehiclerendering", "drawvehiclehud", "newdrawweaponinfo", "drawweaponinfo", "replicatedevent"
        };
        // Finding a path is something bots do
        private static readonly HashSet<string> ServerEvents = new HashSet<string> { "specialhandling", "specialcost", "suggestmovepreparation", "proceedwithmove", "possessedby",
            "lockonwarning", "takewaterdamage", "breathtimer", "attemptfire", "takedamage", "hearnoise", "seeplayer", "seemonster", "enemynotvisible" };
        // The HUD calls these, and the stock HUD only gets loaded when something in the package mentions it
        private static readonly HashSet<string> HudAsks = new HashSet<string> { "chargebar", "getammocount", "wantszoomfade" };
        private static readonly HashSet<string> StartEvents = new HashSet<string> { "prebeginplay", "beginplay", "postbeginplay", "postnetbeginplay", "setinitialstate", "reset" };
        private static readonly string[] Owned = { "controller", "pawn", "inventory", "playerreplicationinfo", "linkedreplicationinfo" };
        private static readonly string[] Effects = { "emitter", "xemitter", "effects", "projector" };

        /// <param name="find">Gets a class by its package and name in lower case, or null. The package is null if it's not known.</param>
        public NetChecker( Func<string, string, ScriptClass> find )
        {
            _Find = find;
        }

        private ScriptClass Find( string name )
        {
            if( string.IsNullOrEmpty( name ) ) return null;
            if( _Classes.TryGetValue( name, out var known ) ) return known;
            return _Classes[name] = _Find( null, name );
        }

        private ScriptClass ParentOf( ScriptClass c )
        {
            var parent = Find( c.Parent );
            // class Pawn extends Engine.Pawn
            if( c.ParentPackage != null && parent != null && !c.ParentPackage.Equals( parent.Package, StringComparison.OrdinalIgnoreCase ) )
            {
                return _Find( c.ParentPackage.ToLowerInvariant(), c.Parent ) ?? (parent == c ? null : parent);
            }
            return parent;
        }

        private static readonly ScriptClass[] NoClasses = new ScriptClass[0];
        private readonly Dictionary<ScriptClass, ScriptClass[]> _Chains = new Dictionary<ScriptClass, ScriptClass[]>();
        private readonly Dictionary<ScriptClass, HashSet<string>> _Families = new Dictionary<ScriptClass, HashSet<string>>();
        private readonly Dictionary<ScriptClass, bool> _Networked = new Dictionary<ScriptClass, bool>();
        private readonly Dictionary<ScriptClass, Dictionary<string, ScriptFunction[]>> _Functions = new Dictionary<ScriptClass, Dictionary<string, ScriptFunction[]>>();

        /// <summary>The class and its parents, nearest first.</summary>
        private ScriptClass[] Chain( ScriptClass c )
        {
            if( c == null ) return NoClasses;
            if( _Chains.TryGetValue( c, out var chain ) ) return chain;
            var list = new List<ScriptClass>();
            for( var x = c; x != null && !list.Contains( x ); x = ParentOf( x ) ) list.Add( x );
            // The last parent may be a class that we don't have, its name still says something
            _Families[c] = new HashSet<string>( list.Select( x => x.Name ).Concat( list.Where( x => x.Parent != null ).Select( x => x.Parent ) ) );
            return _Chains[c] = list.ToArray();
        }

        private bool IsA( ScriptClass c, params string[] names )
        {
            if( c == null ) return false;
            Chain( c );
            var family = _Families[c];
            foreach( string name in names ) if( family.Contains( name ) ) return true;
            return false;
        }
        private string Default( ScriptClass c, string name ) => Chain( c ).Select( x => x.Defaults.TryGetValue( name, out string v ) ? v : null ).FirstOrDefault( v => v != null );
        private ScriptVar FindVar( ScriptClass c, string name ) => Chain( c ).Select( x => x.Vars.TryGetValue( name, out var v ) ? v : null ).FirstOrDefault( v => v != null );
        private ReplicatedName FindReplicated( ScriptClass c, string name ) => Chain( c ).Select( x => x.Replicated.TryGetValue( name, out var r ) ? r : null ).FirstOrDefault( r => r != null );

        private ScriptFunction FindFunction( ScriptClass c, string name, string state = null )
        {
            name = name.ToLowerInvariant();
            foreach( var x in Chain( c ) )
            {
                if( !_Functions.TryGetValue( x, out var functions ) )
                {
                    functions = _Functions[x] = x.Functions.Where( f => !f.IsStateCode ).GroupBy( f => f.Name.ToLowerInvariant() ).ToDictionary( g => g.Key, g => g.ToArray() );
                }
                if( !functions.TryGetValue( name, out var same ) ) continue;
                ScriptFunction global = null;
                foreach( var f in same )
                {
                    if( f.State == null ) global = f;
                    else if( f.State == state ) return f;
                }
                if( global != null ) return global;
            }
            return null;
        }

        /// <summary>Do clients get the server's copy of this actor?</summary>
        private bool IsNetworked( ScriptClass c )
        {
            if( _Networked.TryGetValue( c, out bool known ) ) return known;
            bool networked = GetNetworked( c );
            // Some functions still have to be read for this, don't keep the answer until then
            if( _AllRead ) _Networked[c] = networked;
            return networked;
        }

        private bool _AllRead;

        private bool GetNetworked( ScriptClass c )
        {
            // A MessagingSpectator is a player that the server makes up for the web admin, and nobody spawns a DamageType
            if( !IsA( c, "actor" ) || IsClientOnly( c ) || IsA( c, "messagingspectator", "damagetype" ) ) return false;
            // The login code sets the RemoteRole of a player
            if( IsA( c, "playercontroller" ) ) return true;
            string role = Default( c, "remoterole" );
            return role != null && role != "role_none" || Chain( c ).Any( _SetsRemoteRole.Contains );
        }

        private bool IsClientOnly( ScriptClass c ) => IsA( c, ClientFamilies );
        private bool IsServerOnly( ScriptClass c ) => IsA( c, "gameinfo", "gamerules", "aicontroller", "accesscontrol", "mutator", "messagingspectator", "webapplication", "xwebquery" ) && !IsNetworked( c );
        // The player's own controller and pawn also run functions that aren't simulated
        private bool IsAutonomous( ScriptClass c ) => IsA( c, "playercontroller", "pawn" ) && !IsMonster( c );

        private readonly Dictionary<ScriptClass, bool> _Monsters = new Dictionary<ScriptClass, bool>();

        /// <summary>A pawn that no player ever plays as.</summary>
        private bool IsMonster( ScriptClass c )
        {
            if( c == null || !IsA( c, "pawn" ) ) return false;
            if( _Monsters.TryGetValue( c, out bool known ) ) return known;
            string brain = Default( c, "controllerclass" )?.Trim( '\'' ).Split( '\'', '.' ).Last();
            return _Monsters[c] = IsA( c, "monster" )
                || !IsA( c, "vehicle" ) && !IsPlayed( c ) && brain != null && brain != "aicontroller" && (brain == "none" || IsA( Find( brain ), "aicontroller" ) && !IsA( Find( brain ), "bot" ));
        }

        /// <summary>A game mode has it for its players, or it has commands for them.</summary>
        private bool IsPlayed( ScriptClass c )
        {
            _Players ??= new HashSet<string>( _Loaded.Select( x => x.Defaults.TryGetValue( "defaultplayerclassname", out string name ) ? name.Trim( '"' ).Split( '.' ).Last().ToLowerInvariant() : "" ) );
            return _Family[c].Any( x => _Players.Contains( x.Name ) )
                || Chain( c ).TakeWhile( x => !StockPawns.Contains( x.Name ) ).Any( x => x.Functions.Any( f => f.Flags.Contains( "exec" ) || !f.IsStateCode && DirectionOf( f ) == Direction.ToServer ) );
        }

        private HashSet<string> _Players;
        private static readonly HashSet<string> StockPawns = new HashSet<string> { "pawn", "unrealpawn", "xpawn" };

        /// <summary>Unreal 3 writes reliable and server in front of the function, and only has variables in the block.</summary>
        private bool IsUnreal3 => Find( "worldinfo" ) != null;

        private Direction DirectionOf( ScriptFunction f )
        {
            if( f.Flags.Contains( "server" ) ) return Direction.ToServer;
            if( f.Flags.Contains( "client" ) ) return Direction.ToClient;
            return FindReplicated( f.Owner, f.Name.ToLowerInvariant() )?.Direction ?? Direction.None;
        }

        /// <summary>The parents of the reported classes that weren't found. All classes end at Object.</summary>
        public SortedSet<string> MissingParents { get; } = new SortedSet<string>();

        /// <param name="classes">Everything that may use the checked classes, like the rest of their packages.</param>
        /// <param name="report">The classes to report on.</param>
        public List<Finding> Check( IEnumerable<ScriptClass> classes, ICollection<ScriptClass> report )
        {
            // Always in the same order, or the same problem names another line when somebody checks one file
            classes = classes.OrderBy( c => c.Path, StringComparer.OrdinalIgnoreCase ).ThenBy( c => c.Name, StringComparer.Ordinal ).ToList();
            foreach( var c in classes ) _Classes[c.Name] = c;
            foreach( var c in classes.Where( report.Contains ) ) _Classes[c.Name] = c;
            _Whole.UnionWith( classes );
            foreach( var c in classes )
            {
                foreach( var x in Chain( c ) )
                {
                    if( !_Sides.ContainsKey( x ) ) Load( x );
                }
            }
            foreach( var c in _Loaded ) foreach( var f in c.Functions ) ReadFunction( f );
            _AllRead = true;
            FindSides( report );

            var findings = new List<Finding>();
            foreach( var c in report )
            {
                var top = Chain( c ).Last();
                if( top.Parent != null && top.Parent != "object" && top.Parent != top.Name ) MissingParents.Add( top.Parent );
                CheckReplicationBlock( c, findings );
                CheckSimulated( c, findings );
                CheckNames( c, findings );
                CheckTraffic( c, findings );
            }
            CheckVariables( report, findings );
            CheckCalls( report, findings );
            CheckSpawns( report, findings );
            CheckSentValues( report, findings );
            CheckOtherSpawns( report, findings );
            CheckOwnedSounds( report, findings );
            CheckStarts( report, findings );
            CheckCounters( report, findings );
            CheckPackages( report, findings );
            // Calling a function on Level.Game is one problem, not two
            var games = new HashSet<(ScriptClass, int)>( findings.Where( f => f.Rule == "no-game-on-clients" ).Select( f => (f.Class, f.Line) ) );
            findings.RemoveAll( f => f.Rule == "call-does-nothing" && games.Contains( (f.Class, f.Line) ) );
            return findings.Where( f => !IsMuted( f ) ).OrderBy( f => f.Class.Path ).ThenBy( f => f.Pos ).ToList();
        }

        private void Load( ScriptClass c )
        {
            _Loaded.Add( c );
            foreach( var s in c.Structs ) if( !_Structs.ContainsKey( s.Key ) ) _Structs[s.Key] = s.Value;
            ReadSides( c, null );
        }

        private void ReadSides( ScriptClass c, Func<ScriptFunction, int, Sides> canBeSet )
        {
            if( !_Sides.TryGetValue( c, out var sides ) )
            {
                sides = _Sides[c] = new Sides[c.Tokens.Length];
                _Matters[c] = new Sides[c.Tokens.Length];
            }
            ScriptFunction current = null;
            var reader = new SideReader( c, sides, canBeSet == null ? _Matters[c] : null, canBeSet == null ? (Func<int, Sides>)null : i => canBeSet( current, i ) ) { IsAlone = _Alone.Contains( c ) };
            if( canBeSet != null ) reader.Answer = ( from, to ) => AnswerOf( c, from, to );
            foreach( var f in c.Functions )
            {
                current = f;
                reader.Read( f.From, f.To, f.IsStateCode );
            }
        }

        private Dictionary<(ScriptClass, int), Call> _CallAt;
        private readonly List<ScriptFunction> _Reading = new List<ScriptFunction>();
        private int _Circle = int.MaxValue;
        private readonly Dictionary<ScriptFunction, (Sides True, Sides False)> _Answers = new Dictionary<ScriptFunction, (Sides, Sides)>();
        private static readonly (Sides True, Sides False) Anything = (Sides.Both, Sides.Both);

        /// <summary>IsDebugModeAllowed() is Level.NetMode == NM_Standalone somewhere else.</summary>
        private (Sides True, Sides False)? AnswerOf( ScriptClass c, int from, int to )
        {
            int last = -1;
            for( int i = from; i < to; ++i )
            {
                if( c.Tokens[i].Is( "(" ) || c.Tokens[i].Is( "[" ) )
                {
                    last = i - 1;
                    i = c.Close( i );
                }
                else if( c.Tokens[i].Kind == TokenKind.Symbol && !c.Tokens[i].Is( "." ) ) return null;
            }
            if( last < from || !_CallAt.TryGetValue( (c, last), out var call ) || call.Target == null ) return null;
            var targets = TargetsOf( call ).Take( 9 ).ToList();
            if( targets.Count == 0 || targets.Count > 8 ) return null;
            var all = (True: Sides.Nowhere, False: Sides.Nowhere);
            foreach( var target in targets )
            {
                var one = AnswerOf( target );
                // Whoever skips the function gets False
                var runs = call.IsForeign || target.IsStatic ? Sides.Both : CanRun( target );
                all = (all.True | one.True & runs, all.False | one.False | ~runs & Sides.Both);
            }
            return all;
        }

        private (Sides True, Sides False) AnswerOf( ScriptFunction f )
        {
            if( f.IsNative || f.IsEmpty || f.ReturnType != "bool" || f.To - f.From > 80 || !_Whole.Contains( f.Owner ) ) return Anything;
            // A mod can put something else in a delegate, or in a hook that's only there to be changed
            if( f.Flags.Contains( "delegate" ) || f.To - f.From <= 3 && !f.IsStatic && !f.Flags.Contains( "final" ) && !f.Flags.Contains( "private" ) ) return Anything;
            if( _Answers.TryGetValue( f, out var known ) ) return known;
            int open = _Reading.IndexOf( f );
            if( open >= 0 )
            {
                _Circle = Math.Min( _Circle, open );
                return Anything;
            }
            int at = _Reading.Count;
            _Reading.Add( f );
            var c = f.Owner;
            var reader = new SideReader( c, new Sides[c.Tokens.Length], null, i => CanBeSet( f, i ) ) { IsAlone = _Alone.Contains( c ), Answer = ( from, to ) => AnswerOf( c, from, to ) };
            reader.Read( f.From, f.To, false );
            _Reading.RemoveAt( at );
            // Functions that call each other in a circle, the first one can't know more than the others
            bool isCircle = _Circle <= at;
            if( _Circle >= at ) _Circle = int.MaxValue;
            return _Answers[f] = isCircle ? Anything : (reader.ReturnsTrue, reader.ReturnsFalse);
        }

        private Sides CanBeSet( ScriptFunction f, int i )
        {
            string name = f.Owner.Tokens[i].Text;
            return f.Locals.ContainsKey( name ) ? PossibleLocal( f, name ) : FindVar( f.Owner, name ) is { } v ? Possible( v ) : Sides.Both;
        }

        /// <summary>// netcheck: ok on the line, or on the one above it.</summary>
        private static bool IsMuted( Finding f )
        {
            string s = f.Class.Source;
            var ends = new[] { '\n', '\r' };
            int end = s.IndexOfAny( ends, f.Pos );
            int start = f.Pos == 0 ? 0 : s.LastIndexOfAny( ends, f.Pos - 1 ) + 1;
            if( HasOk( s.Substring( start, (end < 0 ? s.Length : end) - start ) ) ) return true;
            // Or in a comment of its own on the line above
            string above = s.Substring( 0, start ).TrimEnd( ends );
            above = above.Substring( above.LastIndexOfAny( ends ) + 1 ).Trim();
            return above.StartsWith( "//" ) && HasOk( above );
        }

        private static bool HasOk( string line ) => line.IndexOf( "netcheck: ok", StringComparison.OrdinalIgnoreCase ) >= 0;

        #region Reading functions

        private static bool IsAssign( Token t ) => t.Is( "=" ) || t.Is( "+=" ) || t.Is( "-=" ) || t.Is( "*=" ) || t.Is( "/=" ) || t.Is( "$=" ) || t.Is( "@=" ) || t.Is( "++" ) || t.Is( "--" );

        private void ReadFunction( ScriptFunction f )
        {
            var tokens = f.Owner.Tokens;
            for( int i = f.From; i < f.To; ++i )
            {
                var t = tokens[i];
                // That's the size of the array, nothing in it gets used
                if( t.Is( "arraycount" ) && i + 1 < f.To && tokens[i + 1].Is( "(" ) )
                {
                    i = f.Owner.Close( i + 1 );
                    continue;
                }
                bool starts = t.Kind == TokenKind.Word && !(i > f.From && tokens[i - 1].Is( "." ));
                if( starts ) ReadChain( f, i, f.To );
            }
        }

        /// <summary>Follows A.B(C).D and notes the variables and functions in it.</summary>
        private void ReadChain( ScriptFunction f, int start, int end )
        {
            var self = f.Owner;
            var tokens = self.Tokens;
            string TextAt( int at ) => at < tokens.Length ? tokens[at].Text : "";
            string type = null;         // the class of what's in front of the dot
            Access last = null, before = null;
            Call lastCall = null;
            bool isStatic = false, isSuper = false, isGlobal = false;
            int i = start;
            bool first = true;
            while( true )
            {
                var t = tokens[i];
                string name = t.Text;
                int next = i + 1;
                bool isCall = next < end && tokens[next].Is( "(" );
                int args = next;
                if( isCall ) next = self.Close( next ) + 1;
                var on = first || isSuper || isGlobal ? self : Find( type );
                string result = null;
                bool foreign = !first && !isSuper && !isGlobal;
                bool wasSuper = isSuper;
                var via = foreign ? before : null;
                before = null;
                bool wasGlobal = isGlobal;
                isSuper = isGlobal = false;
                Access access = null;
                lastCall = null;

                if( first && name == "class" && next < end && tokens[next].Kind == TokenKind.Name )
                {
                    result = tokens[next].Text.Split( '.' ).Last();
                    isStatic = true;
                    ++next;
                }
                // class<Weapon>( WeaponClass ).static.Something()
                else if( first && name == "class" && next + 3 < end && tokens[next].Is( "<" ) && tokens[next + 1].Kind == TokenKind.Word )
                {
                    int open = next + 2;
                    while( open + 1 < end && (tokens[open].Is( "." ) || tokens[open].Kind == TokenKind.Word) ) ++open;
                    if( !tokens[open].Is( ">" ) || !tokens[open + 1].Is( "(" ) ) return;
                    result = tokens[open - 1].Text;
                    isStatic = true;
                    next = self.Close( open + 1 ) + 1;
                }
                else if( first && next < end && tokens[next].Kind == TokenKind.Name ) return;    // Texture'Some.Thing'
                else if( first && name == "self" ) result = self.Name;
                else if( first && name == "super" )
                {
                    isSuper = true;
                    result = isCall ? TextAt( args + 1 ) : self.Parent;
                }
                else if( first && name == "global" ) isGlobal = true;
                else if( name == "default" || name == "static" || name == "const" )
                {
                    isStatic = true;
                    result = first ? self.Name : type;
                }
                else if( isCall )
                {
                    var target = on == null ? null : wasSuper ? FindFunction( type == self.Parent ? ParentOf( self ) : Find( type ), name ) : FindFunction( on, name, foreign || wasGlobal ? null : f.State );
                    if( target == null && first && Find( name ) != null ) result = name;     // a cast
                    else
                    {
                        result = target?.ReturnType;
                        if( name == "spawn" )
                        {
                            var spawned = SpawnedClass( f, args );
                            if( spawned != null && args + 4 < tokens.Length )
                            {
                                result = spawned.Name;
                                _Spawns.Add( (f, spawned, i, tokens[args + 2].Kind == TokenKind.Name && tokens[args + 3].Is( "," ) && !tokens[args + 4].Is( "," )) );
                            }
                            else if( args + 3 < end && tokens[args + 2].Is( "," ) && !tokens[args + 3].Is( "," ) )
                            {
                                // Spawn( FlameClass, self )
                                string made = f.Locals.TryGetValue( tokens[args + 1].Text, out string kind ) ? kind : FindVar( self, tokens[args + 1].Text )?.Type;
                                if( made != null && made.StartsWith( "class<" ) && Find( made.Substring( 6 ).TrimEnd( '>' ) ) is { } owned && _Whole.Contains( owned ) && owned.Name != "actor" ) _SetsOwner.Add( owned );
                            }
                        }
                        if( name == "setowner" ) _SetsOwner.Add( on ?? self );
                        // Something.static.Name() counts, but only if it's known which class that is
                        if( !isStatic || target != null )
                        {
                            lastCall = new Call { In = f, Target = target, Name = name, On = on, Token = i, IsForeign = foreign, IsSuper = wasSuper, Via = via };
                            _Calls.Add( lastCall );
                        }
                    }
                }
                else if( first && f.Locals.TryGetValue( name, out string local ) )
                {
                    result = local;
                    access = null;
                }
                else
                {
                    var v = on == null ? null : FindVar( on, name );
                    // Slots[2].Holder.Health = 1 changes the Holder, not the Slots
                    if( v == null && type != null && _Structs.TryGetValue( type, out var members ) && members.TryGetValue( name, out var member ) ) result = member.Type;
                    if( v != null )
                    {
                        result = v.Type;
                        if( !isStatic )
                        {
                            access = new Access { In = f, Var = v, Token = i, IsRead = true, IsForeign = foreign, Via = via };
                            _Accesses.Add( access );
                            if( Find( v.Type ) != null ) before = access;
                        }
                    }
                    if( name == "remoterole" && !foreign && next + 1 < end && tokens[next].Is( "=" ) && !tokens[next + 1].Is( "role_none" ) )
                    {
                        // UT3's Actor has a ForceNetRelevant() that does it, that says nothing about the classes below it
                        if( self.Name != "actor" ) _SetsRemoteRole.Add( self );
                    }
                }
                while( next < end && tokens[next].Is( "[" ) ) next = self.Close( next ) + 1;

                // Position.X = 1 changes Position, Other.Health = 1 doesn't change Other
                if( access != null ) last = access;
                else if( !first && Find( type ) != null && !(name == "length" && last != null && last.Var.IsDynamicArray) || isCall ) last = null;

                if( next + 1 < end && tokens[next].Is( "." ) && tokens[next + 1].Kind == TokenKind.Word )
                {
                    if( isStatic && name != "default" && name != "static" && name != "class" && name != "const" ) isStatic = false;
                    type = result;
                    if( type != null && type.StartsWith( "class<" ) ) type = type.Substring( 6 ).TrimEnd( '>' );
                    first = false;
                    // Things.Length = 0, Things.Remove( 0, 1 )
                    string what = tokens[next + 1].Text;
                    if( last != null && last == access && last.Var.IsDynamicArray && (what == "remove" || what == "insert") ) last.IsWrite = true;
                    i = next + 1;
                    continue;
                }

                if( last != null )
                {
                    bool counts = start > f.From && (tokens[start - 1].Is( "++" ) || tokens[start - 1].Is( "--" ));
                    bool after = next < end && IsAssign( tokens[next] );
                    if( counts || after )
                    {
                        last.IsWrite = true;
                        last.IsMember = access == null;
                        // A = 1 alone doesn't read it
                        last.IsRead = false;
                    }
                    else if( FillsOutParam( f, start, next ) ) last.IsWrite = true;
                }
                if( lastCall != null && start > f.From )
                {
                    var p = tokens[start - 1];
                    lastCall.UsesResult = p.Is( "=" ) || p.Is( "return" ) || p.Is( "(" ) || p.Is( "," ) || p.Kind == TokenKind.Symbol && !p.Is( ";" ) && !p.Is( "{" ) && !p.Is( "}" ) && !p.Is( ")" ) && !p.Is( ":" );
                }
                return;
            }
        }

        private ScriptClass SpawnedClass( ScriptFunction f, int args )
        {
            var tokens = f.Owner.Tokens;
            if( args + 2 >= tokens.Length ) return null;
            if( tokens[args + 1].Is( "class" ) && tokens[args + 2].Kind == TokenKind.Name ) return Find( tokens[args + 2].Text.Split( '.' ).Last() );
            return null;
        }

        /// <summary>Is start to end a whole argument that the function writes to?</summary>
        private bool FillsOutParam( ScriptFunction f, int start, int end )
        {
            var tokens = f.Owner.Tokens;
            if( start <= f.From || end >= f.To || !tokens[start - 1].Is( "(" ) && !tokens[start - 1].Is( "," ) || !tokens[end].Is( ")" ) && !tokens[end].Is( "," ) ) return false;
            int index = 0, i = start - 1;
            for( int depth = 0; i > f.From; --i )
            {
                if( tokens[i].Is( ")" ) ) ++depth;
                else if( tokens[i].Is( "(" ) && depth-- == 0 ) break;
                else if( tokens[i].Is( "," ) && depth == 0 ) ++index;
            }
            if( i <= f.From || tokens[i - 1].Kind != TokenKind.Word ) return false;
            string name = tokens[i - 1].Text;
            // The class in front isn't looked up here, a function with this name somewhere up the parents is close enough
            var target = FindFunction( f.Owner, name );
            if( target != null ) return index < target.Params.Count && target.Params[index].IsOut;
            return false;
        }

        private readonly HashSet<ScriptFunction> _Forgotten = new HashSet<ScriptFunction>();

        #endregion

        #region Who runs what

        /// <summary>The single player ladder and the level behind the menu.</summary>
        private static bool IsOffline( ScriptClass c ) => c.Name.StartsWith( "ut2sp_" ) || c.Name.StartsWith( "intro_" );

        private static bool IsDebug( ScriptFunction f ) => f.Name.IndexOf( "debug", StringComparison.OrdinalIgnoreCase ) >= 0 || f.Name.Equals( "DrawRoute", StringComparison.OrdinalIgnoreCase );

        /// <summary>Only servers get there.</summary>
        private static bool IsServer( Sides side ) => side != Sides.Nowhere && (side & Sides.Client) == 0;

        /// <summary>Only clients get there.</summary>
        private static bool IsClient( Sides side ) => side != Sides.Nowhere && (side & Sides.Server) == 0;

        /// <summary>The clients that have this actor at all.</summary>
        // Somebody who plays a monster runs all of it on their own game, so only the others can miss something
        private Sides Audience( ScriptClass c ) =>
            IsA( c, "playercontroller", "inventory", "weaponfire" ) ? Sides.Owner : IsMonster( c ) ? Sides.Others : Sides.Client;

        // ProcessState and GotoState aren't sent, clients only get to a state if something they run goes there
        private readonly Dictionary<string, List<(ScriptClass On, Sides Sides)>> _Entries = new Dictionary<string, List<(ScriptClass, Sides)>>();
        private bool _KnowsStates;

        private void FindStates()
        {
            var entries = new Dictionary<string, List<(ScriptClass, Sides)>>();
            void Add( string state, ScriptClass on, Sides sides )
            {
                if( !entries.TryGetValue( state, out var list ) ) entries[state] = list = new List<(ScriptClass, Sides)>();
                list.Add( (on, sides) );
            }
            foreach( var c in _Loaded )
            {
                foreach( string state in c.AutoStates ) Add( state, c, Sides.Both );
                if( c.Defaults.TryGetValue( "initialstate", out string first ) ) Add( first.Trim( '\'', '"' ).Split( '.' ).Last(), c, Sides.Both );
            }
            foreach( var call in _Calls )
            {
                if( call.Name != "gotostate" ) continue;
                var side = SideAt( call );
                if( (side & Sides.Client) == 0 ) continue;
                var tokens = call.In.Owner.Tokens;
                var name = tokens[Math.Min( call.Token + 2, tokens.Length - 1 )];
                // GotoState( NextState ) could be any of them, GotoState( '' ) and GotoState( , 'Label' ) go nowhere new
                if( name.Kind == TokenKind.Symbol || name.Text == "" || name.Is( "none" ) || name.Is( "initialstate" ) ) continue;
                Add( name.Kind == TokenKind.Name ? name.Text : "*", call.On ?? call.In.Owner, side );
            }
            _Entries.Clear();
            foreach( var x in entries ) _Entries[x.Key] = x.Value;
            _KnowsStates = true;
        }

        /// <summary>Who can be in the state of this function?</summary>
        private Sides InState( ScriptFunction f )
        {
            if( f.State == null || !_KnowsStates || !IsNetworked( f.Owner ) || !_Whole.Contains( f.Owner ) || IsA( f.Owner, "playercontroller" ) ) return Sides.Both;
            var sides = Sides.Server;
            string state = f.State.ToLowerInvariant();
            foreach( var x in _Entries )
            {
                if( x.Key != "*" && x.Key != state && !IsStateBelow( x.Key, state, f.Owner ) ) continue;
                foreach( var (on, there) in x.Value ) if( Related( on, f.Owner ) ) sides |= there;
            }
            return sides;
        }

        private bool IsStateBelow( string state, string parent, ScriptClass c )
        {
            for( int i = 0; i < 8; ++i )
            {
                state = _Family[c].Concat( Chain( c ) ).Select( x => x.StateParents.TryGetValue( state, out string p ) ? p : null ).FirstOrDefault( p => p != null );
                if( state == null || state == parent ) return state != null;
            }
            return false;
        }

        private Sides SideAt( ScriptFunction f, int token ) => _Runs[f] & _Sides[f.Owner][token];
        // Weapon.Fire() can't happen for somebody whose Weapon is always None
        private Sides SideAt( Access a ) => SideAt( a.In, a.Token ) & Through( a.Via );
        private Sides SideAt( Call c ) => SideAt( c.In, c.Token ) & Through( c.Via );
        private Sides Through( Access via ) => via == null ? Sides.Both : Through( via.Via ) & Possible( via.Var );
        private Sides ReadAt( Access a ) => SideAt( a ) & _Matters[a.In.Owner][a.Token];

        private readonly HashSet<ScriptClass> _Whole = new HashSet<ScriptClass>();
        private readonly Dictionary<ScriptVar, Sides> _Possible = new Dictionary<ScriptVar, Sides>();
        private readonly Dictionary<ScriptClass, Sides> _Exists = new Dictionary<ScriptClass, Sides>();
        private Dictionary<ScriptVar, Access[]> _Writes;
        private ILookup<ScriptFunction, Access> _AccessesIn;
        private ILookup<ScriptClass, (ScriptFunction In, ScriptClass Class, int Token, bool HasOwner)> _SpawnsOf;
        /// <summary>A class with everything below it.</summary>
        private ILookup<ScriptClass, ScriptClass> _Family;
        private HashSet<ScriptVar> _HasDefault;

        /// <summary>
        /// Starts with every line that the checks around it don't rule out. Then it looks who can have something in the
        /// variables and who has the actors, and tries again without the lines that turned out to be impossible.
        /// </summary>
        private void FindSides( ICollection<ScriptClass> report )
        {
            _Family = _Loaded.SelectMany( x => Chain( x ).Select( c => (c, x) ) ).ToLookup( p => p.c, p => p.x );
            _SpawnsOf = _Spawns.ToLookup( s => s.Class );
            _AccessesIn = _Accesses.ToLookup( a => a.In );
            _Writes = _Accesses.Where( a => a.IsWrite ).GroupBy( a => a.Var ).ToDictionary( g => g.Key, g => g.ToArray() );
            _HasDefault = new HashSet<ScriptVar>( _Loaded.SelectMany( c => c.Defaults.Where( d => !IsNothing( d.Value ) ).Select( d => FindVar( c, d.Key ) ) ).Where( v => v != null ) );
            foreach( var c in _Loaded )
            {
                if( !IsA( c, "actor" ) || IsServerOnly( c ) || IsPlaced( c ) || _Family[c].Any( IsNetworked ) ) continue;
                _Alone.Add( c );
                ReadSides( c, null );
            }
            FindWhoRunsWhat();
            NarrowDown();
            NarrowDown();
            FindLate();
            // When somebody adds the missing replication, clients also get to what's behind if( Effect != None )
            var missing = new List<Finding>();
            CheckVariables( report, missing );
            foreach( var f in missing )
            {
                if( f.Rule == "needs-replication" && f.Severity == Severity.Warning ) _Fixed.Add( f.Class.Vars[f.Class.Source.Substring( f.Pos, f.Length ).ToLowerInvariant()] );
            }
            if( _Fixed.Count > 0 ) NarrowDown();
        }

        private readonly HashSet<ScriptClass> _Alone = new HashSet<ScriptClass>(), _MadeByClients = new HashSet<ScriptClass>();
        private readonly HashSet<ScriptVar> _Fixed = new HashSet<ScriptVar>();

        private void NarrowDown()
        {
            var possible = _Loaded.Where( _Whole.Contains ).SelectMany( c => c.Vars.Values ).ToDictionary( v => v, GetPossible );
            var exists = _Whole.ToDictionary( c => c, GetExists );
            FindStates();
            foreach( var x in possible ) _Possible[x.Key] = x.Value;
            foreach( var x in exists ) _Exists[x.Key] = x.Value;
            // The first time around nobody has looked into functions like HasAuthority() yet, that's too early to tell
            if( _CallAt != null )
            {
                var made = _Whole.Where( IsMadeByClients ).ToList();
                _Alone.ExceptWith( _MadeByClients );
                _MadeByClients.Clear();
                _MadeByClients.UnionWith( made.Where( _Alone.Add ).ToList() );
            }
            _Answers.Clear();
            if( _CallAt == null )
            {
                _CallAt = new Dictionary<(ScriptClass, int), Call>();
                foreach( var call in _Calls ) _CallAt[(call.In.Owner, call.Token)] = call;
            }
            foreach( var c in _Loaded )
            {
                ReadSides( c, CanBeSet );
            }
            FindWhoRunsWhat();
        }

        private static bool IsNothing( string value ) => value == "false" || value == "none" || value == "\"\"" || value.Trim( '0', '.', '-', '+' ) == "";

        /// <summary>Who can have something else than 0, False or None in it.</summary>
        private Sides Possible( ScriptVar v ) => _Possible.TryGetValue( v, out var sides ) ? sides : Sides.Both;

        private readonly Dictionary<(ScriptFunction, string), Sides> _Locals = new Dictionary<(ScriptFunction, string), Sides>();

        /// <summary>G = DeathMatch(Level.Game) is None on clients, PC = Level.GetLocalPlayerController() on a dedicated server.</summary>
        private Sides PossibleLocal( ScriptFunction f, string name )
        {
            if( _Locals.TryGetValue( (f, name), out var known ) ) return known;
            var tokens = f.Owner.Tokens;
            var sides = f.Params.Any( p => p.Name == name ) ? Sides.Both : Sides.Nowhere;
            for( int i = f.From; i + 1 < f.To && sides != Sides.Both; ++i )
            {
                if( !tokens[i].Is( name ) || i > f.From && tokens[i - 1].Is( "." ) ) continue;
                // It could also be filled in by a foreach or an out parameter
                if( tokens[i - 1].Is( "," ) && (tokens[i + 1].Is( ")" ) || tokens[i + 1].Is( "," )) ) sides = Sides.Both;
                if( !tokens[i + 1].Is( "=" ) ) continue;
                int end = i + 2;
                while( end < f.To && !tokens[end].Is( ";" ) ) ++end;
                if( end == i + 3 && tokens[i + 2].Is( "none" ) ) continue;
                int game = tokens[end - 1].Is( ")" ) ? end - 2 : end - 1;
                if( tokens[game].Is( "game" ) && tokens[game - 1].Is( "." ) && (tokens[game - 2].Is( "level" ) || tokens[game - 2].Is( "worldinfo" )) ) sides |= Sides.Server;
                else if( end - 3 > i && tokens[end - 3].Is( "getlocalplayercontroller" ) ) sides |= Sides.Host | Sides.Client;
                else sides = Sides.Both;
            }
            return _Locals[(f, name)] = sides == Sides.Nowhere ? Sides.Both : sides;
        }

        private static readonly Access[] NoAccesses = new Access[0];

        private Sides GetPossible( ScriptVar v )
        {
            // The C++ code, the ini, a mapper or a class that we haven't seen could set it too
            if( _Fixed.Contains( v ) || IsEngineVar( v ) || !_Whole.Contains( v.Owner ) || _HasDefault.Contains( v ) || v.Flags.Overlaps( SetElsewhere ) ) return Sides.Both;
            if( v.Flags.Contains( "editable" ) && !IsA( v.Owner, "inventory", "projectile", "weaponfire", "pawn", "controller" ) ) return Sides.Both;
            if( FindReplicated( v.Owner, v.Name.ToLowerInvariant() ) != null ) return Sides.Both;
            var sides = Sides.Nowhere;
            // Nothing ever sets it. In a class with C++ code that could still happen in there
            bool isCleared = !v.Owner.IsNative && !_Writes.ContainsKey( v );
            foreach( var a in _Writes.TryGetValue( v, out var writes ) ? writes : (IEnumerable<Access>)NoAccesses )
            {
                var tokens = a.In.Owner.Tokens;
                if( !a.IsRead && a.Token + 3 < tokens.Length && tokens[a.Token + 1].Is( "=" ) && tokens[a.Token + 3].Is( ";" ) && IsNothing( tokens[a.Token + 2].Text ) )
                {
                    isCleared = true;
                    continue;
                }
                isCleared = false;
                sides |= SideAt( a );
                if( sides == Sides.Both ) return sides;
            }
            // Only ever set to False or None, so whatever waits for it never happens
            return sides == Sides.Nowhere && !isCleared ? Sides.Both : sides;
        }

        private static readonly string[] SetElsewhere = { "config", "globalconfig", "localized", "input", "native", "travel" };

        /// <summary>An actor that's never sent is only there for the ones who spawn it.</summary>
        private Sides GetExists( ScriptClass c )
        {
            if( !IsA( c, "actor" ) || IsNetworked( c ) || IsPlaced( c ) || IsClientOnly( c ) || IsServerOnly( c ) ) return Sides.Both;
            var sides = Sides.Nowhere;
            foreach( var x in _Family[c] )
            {
                if( IsNetworked( x ) || Mentioned.Contains( x.Name ) ) return Sides.Both;
                foreach( var s in _SpawnsOf[x] ) sides |= SideAt( s.In, s.Token );
            }
            return sides == Sides.Nowhere ? Sides.Both : sides;
        }

        /// <summary>Only the player's own game spawns it. What you spawn yourself is yours, so all its functions run.</summary>
        private bool IsMadeByClients( ScriptClass c )
        {
            if( !IsA( c, "actor" ) || !IsNetworked( c ) || IsPlaced( c ) || IsA( c, "controller", "pawn", "inventory" ) ) return false;
            var sides = Sides.Nowhere;
            foreach( var x in _Family[c] )
            {
                if( Mentioned.Contains( x.Name ) ) return false;
                foreach( var s in _SpawnsOf[x] ) sides |= SideAt( s.In, s.Token );
            }
            return (sides & Sides.Client) != 0 && !sides.HasFlag( Sides.Dedicated );
        }

        private HashSet<string> _Mentioned;

        /// <summary>The classes that show up in other places than Spawn( class'This' ).</summary>
        private HashSet<string> Mentioned
        {
            get
            {
                if( _Mentioned != null ) return _Mentioned;
                _Mentioned = new HashSet<string>();
                var spawned = new HashSet<(ScriptClass, int)>( _Spawns.Select( s => (s.In.Owner, s.Token + 3) ) );
                foreach( var c in _Loaded )
                {
                    for( int i = 0; i < c.Tokens.Length; ++i )
                    {
                        var t = c.Tokens[i];
                        bool isClass = t.Kind == TokenKind.Name && i > 0 && c.Tokens[i - 1].Is( "class" );
                        if( !isClass && t.Kind != TokenKind.Text || spawned.Contains( (c, i) ) ) continue;
                        // class'This'.default.Damage, and ForEach AllActors( class'This', X )
                        if( isClass && i + 1 < c.Tokens.Length && c.Tokens[i + 1].Is( "." ) || isClass && i > 2 && c.Tokens[i - 3].Text.EndsWith( "actors" ) ) continue;
                        _Mentioned.Add( t.Text.Trim( '"' ).ToLowerInvariant().Split( '.' ).Last() );
                    }
                    foreach( string value in c.Defaults.Values.Concat( c.ObjectDefaults ) )
                    {
                        foreach( string part in value.Split( '\'', '"', '(', ')', ',', '=' ) ) _Mentioned.Add( part.Split( '.' ).Last().Trim().ToLowerInvariant() );
                    }
                }
                return _Mentioned;
            }
        }

        private ILookup<string, ScriptFunction> _Named;
        private HashSet<string> _Called;
        private ILookup<ScriptFunction, Call> _CallsIn, _CallsOf;
        private readonly Dictionary<(string, ScriptClass), ScriptFunction[]> _Targets = new Dictionary<(string, ScriptClass), ScriptFunction[]>();
        private static readonly ScriptFunction[] NoFunctions = new ScriptFunction[0];

        /// <summary>The functions that a call may end up in.</summary>
        private IEnumerable<ScriptFunction> TargetsOf( Call call )
        {
            // The engine calls this one back
            string name = call.Name == "settimer" ? "timer" : call.Name;
            if( call.IsSuper && call.Name != "settimer" ) return call.Target != null ? new[] { call.Target } : NoFunctions;
            if( call.On == null ) return _Named[name];
            if( _Targets.TryGetValue( (name, call.On), out var known ) ) return known;
            return _Targets[(name, call.On)] = _Named[name].Where( x => Related( x.Owner, call.On ) ).ToArray();
        }

        /// <summary>Nobody seems to call it.</summary>
        private static readonly string[] MadeByScript = { "projectile", "effects", "emitter", "xemitter", "projector", "weaponfire", "inventoryattachment", "damagetype" };
        private HashSet<string> _InUse;

        /// <summary>Nothing in what we've read mentions the class, so it's probably an old one that nobody spawns anymore.</summary>
        private bool IsUnused( ScriptClass c )
        {
            if( _InUse == null )
            {
                _InUse = new HashSet<string>();
                var byName = _Loaded.ToLookup( x => x.Name );
                var queue = new Queue<ScriptClass>( _Loaded.Where( x => !IsA( x, MadeByScript ) || !_Whole.Contains( x ) ) );
                var done = new HashSet<ScriptClass>( queue );
                while( queue.Count > 0 )
                {
                    var x = queue.Dequeue();
                    var words = x.Tokens.Where( t => t.Kind != TokenKind.Symbol && t.Kind != TokenKind.Number ).Select( t => t.Text )
                        .Concat( x.Defaults.Values ).Concat( x.ObjectDefaults ).SelectMany( w => w.Split( '.', '\'', '"', '(', ')', ',', '=', ' ' ) );
                    foreach( string word in words )
                    {
                        if( word == x.Name || !_InUse.Add( word ) ) continue;
                        // What a bomb spawns only counts if something drops that bomb. Its parents get used along with it
                        foreach( var used in byName[word].SelectMany( Chain ) ) if( done.Add( used ) ) queue.Enqueue( used );
                    }
                }
            }
            return IsA( c, MadeByScript ) && _Whole.Contains( c ) && !_Family[c].Any( x => _InUse.Contains( x.Name ) );
        }

        private bool IsUnused( ScriptFunction f ) =>
            !f.IsStateCode && !_Called.Contains( f.Name.ToLowerInvariant() ) && !f.Flags.Contains( "event" ) && !f.Flags.Contains( "exec" ) && !f.Flags.Contains( "delegate" ) && !IsEngineEvent( f );

        private void FindWhoRunsWhat()
        {
            if( _Named == null )
            {
                _Named = _Loaded.SelectMany( c => c.Functions ).Where( f => !f.IsStateCode ).ToLookup( f => f.Name.ToLowerInvariant() );
                // Its own Super.Something() doesn't mean that anybody calls Something
                _Called = new HashSet<string>( _Calls.Where( c => !c.IsSuper || !c.Name.Equals( c.In.Name, StringComparison.OrdinalIgnoreCase ) ).Select( c => c.Name ) );
                _CallsIn = _Calls.ToLookup( c => c.In );
                _CallsOf = _Calls.Where( c => c.Target != null ).ToLookup( c => c.Target );
            }
            var queue = new Queue<(ScriptFunction, ScriptClass)>();
            // Which class it runs in, with everything below that. When one melee gun fires on clients, the other guns with the same parent still don't
            var runsIn = new Dictionary<ScriptFunction, Dictionary<ScriptClass, Sides>>();

            void AddFor( ScriptFunction f, ScriptClass self, Sides sides )
            {
                sides &= CanRun( f );
                if( !runsIn.TryGetValue( f, out var known ) ) known = runsIn[f] = new Dictionary<ScriptClass, Sides>();
                // It's in so many by now that they may as well all count
                if( self != f.Owner && (known.Count > 40 || IsA( f.Owner, self.Name )) ) self = f.Owner;
                known.TryGetValue( self, out var old );
                var covered = old;
                foreach( var x in known ) if( (sides & ~covered) != 0 && x.Key != self && IsA( self, x.Key.Name ) ) covered |= x.Value;
                if( (sides & ~covered) == 0 ) return;
                known[self] = old | sides;
                _Runs[f] |= sides;
                queue.Enqueue( (f, self) );
            }
            void Add( ScriptFunction f, Sides sides ) => AddFor( f, f.Owner, sides );

            foreach( var f in _Loaded.SelectMany( c => c.Functions ) )
            {
                _Runs[f] = Sides.Nowhere;
            }
            foreach( var f in _Loaded.SelectMany( c => c.Functions ) )
            {
                string name = f.Name.ToLowerInvariant();
                var direction = f.IsStateCode ? Direction.None : DirectionOf( f );
                if( IsClientOnly( f.Owner ) ) Add( f, Sides.Client );
                else if( IsServerOnly( f.Owner ) ) Add( f, Sides.Server );
                // The server runs it itself when there's no player to send it to
                else if( direction == Direction.ToClient ) Add( f, MayHaveOwner( f.Owner ) ? Sides.Owner : Sides.Server );
                else if( direction == Direction.ToServer ) Add( f, Sides.Server );
                else if( ClientEvents.Contains( name ) ) Add( f, Sides.Client );
                else if( ServerEvents.Contains( name ) ) Add( f, Sides.Server );
                // Admin commands and cheats get typed on the client too, but those are run by the server
                else if( f.Flags.Contains( "exec" ) ) Add( f, IsA( f.Owner, "adminbase", "cheatmanager" ) ? Sides.Server : Sides.Owner );
                // Clients only have a timer if something they run starts it
                else if( name == "timer" && !f.IsStateCode ) Add( f, Sides.Server );
                else if( f.IsStateCode || f.Flags.Contains( "event" ) || !_Called.Contains( name ) || HudAsks.Contains( name ) || IsEngineEvent( f ) )
                {
                    // The engine only calls the simulated ones on a client
                    Add( f, Sides.Both );
                }
            }

            while( queue.Count > 0 )
            {
                var (f, self) = queue.Dequeue();
                foreach( var call in _CallsIn[f] )
                {
                    var side = runsIn[f][self] & _Sides[f.Owner][call.Token] & Through( call.Via );
                    if( side == Sides.Nowhere ) continue;
                    var on = call.IsForeign ? call.On : self;
                    foreach( var target in TargetsOf( call ) )
                    {
                        if( !call.IsForeign && !call.IsSuper && !Related( target.Owner, self ) ) continue;
                        var direction = call.IsSuper ? Direction.None : DirectionOf( target );
                        var there = side;
                        if( direction == Direction.ToServer && (side & Sides.Client) != 0 ) there = Sides.Server;
                        else if( direction == Direction.ToClient && (side & Sides.Server) != 0 && MayHaveOwner( target.Owner ) ) there = Sides.Owner;
                        // A new pawn isn't the player's own yet at this point, so clients skip what isn't simulated
                        if( BeforeOwned.Contains( f.Name.ToLowerInvariant() ) && !target.IsSimulated && IsA( target.Owner, "pawn" ) ) there &= Sides.Server;
                        AddFor( target, on != null && IsA( on, target.Owner.Name ) ? on : target.Owner, there );
                    }
                }
            }
        }

        private static readonly HashSet<string> BeforeOwned = new HashSet<string> { "prebeginplay", "beginplay", "postbeginplay", "setinitialstate" };

        private readonly HashSet<ScriptFunction> _Late = new HashSet<ScriptFunction>();

        /// <summary>These run in the middle of the game too. The others only do when the map starts or when their own actor has just been spawned.</summary>
        private void FindLate()
        {
            var early = new HashSet<ScriptFunction>();
            var queue = new Queue<ScriptFunction>();
            var late = new Queue<ScriptFunction>();
            foreach( var f in _Loaded.SelectMany( c => c.Functions ) )
            {
                string name = f.Name.ToLowerInvariant();
                if( !f.IsStateCode && name != "reset" && StartEvents.Contains( name ) && early.Add( f ) ) queue.Enqueue( f );
                else if( (f.IsStateCode || !_Called.Contains( name ) || IsEngineEvent( f ) || f.Flags.Contains( "exec" )) && _Late.Add( f ) ) late.Enqueue( f );
            }
            while( queue.Count > 0 )
            {
                var f = queue.Dequeue();
                foreach( var call in _CallsIn[f] )
                {
                    foreach( var target in TargetsOf( call ) )
                    {
                        // A rocket that tells the GRI something does it when it's fired
                        if( call.Name == "settimer" || call.IsForeign && !IsFromTheStart( f.Owner ) && !IsNew( f, call.Token ) )
                        {
                            if( _Late.Add( target ) ) late.Enqueue( target );
                        }
                        else if( early.Add( target ) ) queue.Enqueue( target );
                    }
                }
            }
            while( late.Count > 0 )
            {
                foreach( var call in _CallsIn[late.Dequeue()] )
                {
                    // Mine = Spawn( class'NCMine' ); Mine.Setup();
                    if( call.IsForeign && IsNew( call.In, call.Token ) ) continue;
                    foreach( var target in TargetsOf( call ) ) if( _Late.Add( target ) ) late.Enqueue( target );
                }
            }
        }

        private bool IsFromTheStart( ScriptClass c ) => IsA( c, "gameinfo", "mutator", "gamerules", "gamereplicationinfo", "levelinfo" );

        /// <summary>Is the actor in front of this dot one that the same function has just spawned?</summary>
        private static bool IsNew( ScriptFunction f, int token )
        {
            var tokens = f.Owner.Tokens;
            if( token - 2 < f.From || !tokens[token - 1].Is( "." ) || tokens[token - 2].Kind != TokenKind.Word ) return false;
            string name = tokens[token - 2].Text;
            for( int i = token - 3; i > f.From; --i )
            {
                if( !tokens[i].Is( name ) || !tokens[i + 1].Is( "=" ) ) continue;
                for( ; !tokens[i].Is( ";" ) && i < token; ++i ) if( tokens[i].Is( "spawn" ) ) return true;
                return false;
            }
            return false;
        }

        private bool IsLate( Access a ) => a.IsForeign ? !IsNew( a.In, a.Token ) && (_Late.Contains( a.In ) || !IsFromTheStart( a.In.Owner )) : _Late.Contains( a.In );

        private readonly Dictionary<ScriptFunction, bool> _Events = new Dictionary<ScriptFunction, bool>();

        private bool IsEngineEvent( ScriptFunction f )
        {
            if( _Events.TryGetValue( f, out bool known ) ) return known;
            ScriptFunction root = null;
            foreach( var c in Chain( f.Owner ) ) root = FindFunction( c, f.Name ) ?? root;
            return _Events[f] = root != null && root.Flags.Contains( "event" );
        }

        private bool Related( ScriptClass a, ScriptClass b ) => IsA( a, b.Name ) || IsA( b, a.Name );

        /// <summary>PostRender2D isn't one of them, everybody who sees a pawn draws its health bar with that.</summary>
        private static readonly HashSet<string> OwnScreen = new HashSet<string> { "drawhud", "displaydebug", "renderoverlays", "drawcrosshair", "specialdrawcrosshair", "drawweaponinfo" };

        private Sides CanRun( ScriptFunction f )
        {
            var all = Sides.Server | Audience( f.Owner );
            if( IsClientOnly( f.Owner ) ) return f.IsStatic ? Sides.Both : Sides.Client;
            if( IsServerOnly( f.Owner ) ) return f.IsStatic ? Sides.Both : Sides.Server;
            if( !f.IsStatic && _Exists.TryGetValue( f.Owner, out var exists ) ) all &= exists;
            // A body is torn off, so on every client it has the last word and runs everything
            if( IsA( f.Owner, "pawn" ) && !IsA( f.Owner, "vehicle" ) && IsDying( f ) ) return Sides.Server | Sides.Client;
            all &= InState( f );
            // The engine only runs the timers of the player's own pawn, or of a body that's on its own by now
            if( f.Name.Equals( "timer", StringComparison.OrdinalIgnoreCase ) && IsA( f.Owner, "pawn" ) && !IsA( f.Owner, "vehicle" ) && !IsDying( f ) ) all &= ~Sides.Others;
            // State code needs a simulated state on every client, the player's own pawn too (AActor::ProcessState)
            if( f.IsStateCode && IsNetworked( f.Owner ) && !f.IsSimulated ) return Sides.Server;
            if( f.IsStatic ) return Sides.Both;
            // What you see on the screen is drawn by your own game
            if( (IsA( f.Owner, "inventory" ) || IsA( f.Owner, "pawn" ) && OwnScreen.Contains( f.Name.ToLowerInvariant() )) && f.Params.Any( p => p.Type == "canvas" ) ) all &= Sides.Host | Sides.Owner;
            if( !IsNetworked( f.Owner ) || _Alone.Contains( f.Owner ) || f.IsSimulated || f.IsNative ) return all;
            // On other clients a player's pawn is only a copy, those skip it
            if( IsAutonomous( f.Owner ) || DirectionOf( f ) == Direction.ToClient ) return all & (Sides.Server | Sides.Owner);
            return all & Sides.Server;
        }

        #endregion

        #region Checks

        private Finding Report( List<Finding> findings, string rule, Severity severity, ScriptClass c, int pos, int length, string message, string fix )
        {
            var f = new Finding { Rule = rule, Severity = severity, Class = c, Pos = pos, Length = length, Message = message, Fix = fix };
            findings.Add( f );
            return f;
        }

        private static string Display( ScriptClass c ) => c.Source.Substring( c.NamePos, c.Name.Length );

        private void CheckReplicationBlock( ScriptClass c, List<Finding> findings )
        {
            foreach( var pair in c.Replicated )
            {
                var r = pair.Value;
                c.Vars.TryGetValue( pair.Key, out var v );
                if( v != null && v.IsDynamicArray )
                {
                    Report( findings, "dynamic-array", Severity.Error, c, r.Pos, r.Name.Length,
                        $"{r.Name} is a dynamic array, the engine never sends those. It stays empty on clients.",
                        $"Use a fixed size array like {r.Name}[16], or send the entries one by one with a replicated function." );
                }
                else if( v != null && r.Direction == Direction.ToServer )
                {
                    Report( findings, "wrong-way", Severity.Error, c, r.Pos, r.Name.Length,
                        $"{r.Name} is a variable under Role < ROLE_Authority. Variables only go from the server to clients, so it's never sent.",
                        $"Send it to the server with a function in that block, like ServerSet{r.Name}(). If only the player's own game uses it, take it out of the block." );
                }

                var f = v == null ? c.Functions.FirstOrDefault( x => !x.IsStateCode && x.State == null && x.Name.Equals( r.Name, StringComparison.OrdinalIgnoreCase ) ) : null;
                if( f != null && r.Direction == Direction.ToServer && !IsA( c, Owned ) && IsA( c, "actor" ) && !HasOwner( c ) )
                {
                    Report( findings, "no-owner", Severity.Warning, c, r.Pos, r.Name.Length,
                        $"{r.Name} only gets to the server if the player owns this actor, and nothing here gives a {Display( c )} an owner. The server drops the call.",
                        "Spawn it with the PlayerController as its owner or call SetOwner(), or put the function in the PlayerController or its LinkedReplicationInfo." );
                }
            }

            if( c.Replicated.Count > 0 && IsA( c, "actor" ) && !IsClientOnly( c ) && !IsNetworked( c ) && !_Loaded.Any( x => x != c && IsA( x, c.Name ) && IsNetworked( x ) )
                // A function call on an actor of a player opens a channel by itself
                && (c.Replicated.Keys.Any( c.Vars.ContainsKey ) || !IsA( c, Owned ) && !HasOwner( c ))
                && !(IsUE3 && IsPlaced( c )) )
            {
                var r = c.Replicated.Values.First();
                Report( findings, "never-sent", IsUE3 ? Severity.Hint : Severity.Warning, c, r.Pos, r.Name.Length,
                    $"{Display( c )} has a replication block, but its RemoteRole is ROLE_None. Clients never get this actor, so nothing in the block is sent.",
                    "Set RemoteRole=ROLE_SimulatedProxy in defaultproperties, and bAlwaysRelevant=True if everybody has to have it. That sends the position once, an actor that script keeps moving needs ROLE_DumbProxy or bUpdateSimulatedPosition=True. If every player's game spawns its own, the block can go." );
            }
        }

        private static bool IsDying( ScriptFunction f ) =>
            f.State != null && f.State.IndexOf( "dying", StringComparison.OrdinalIgnoreCase ) >= 0 || f.Name.StartsWith( "PlayDying", StringComparison.OrdinalIgnoreCase )
            || OnBodies.Contains( f.Name.ToLowerInvariant() );
        private static readonly HashSet<string> OnBodies = new HashSet<string> { "tornoff", "kimpact", "kskelconvulse" };

        private readonly Dictionary<ScriptClass, bool> _MayHaveOwner = new Dictionary<ScriptClass, bool>();

        /// <summary>Can it be an actor of a player? Only those send functions to somebody.</summary>
        private bool MayHaveOwner( ScriptClass c )
        {
            if( _MayHaveOwner.TryGetValue( c, out bool known ) ) return known;
            return _MayHaveOwner[c] = IsA( c, Owned ) || !IsA( c, "actor" ) || !_Whole.Contains( c ) || HasOwner( c );
        }

        private bool HasOwner( ScriptClass c ) =>
            _SetsOwner.Any( x => Related( x, c ) ) || _Spawns.Any( s => s.HasOwner && Related( s.Class, c ) );

        private void CheckSimulated( ScriptClass c, List<Finding> findings )
        {
            if( !IsNetworked( c ) || IsAutonomous( c ) || IsOffline( c ) ) return;
            foreach( var f in c.Functions )
            {
                if( f.IsStateCode || f.IsSimulated || f.IsNative || f.IsStatic || f.IsEmpty || f.Flags.Contains( "delegate" ) || DirectionOf( f ) != Direction.None ) continue;
                if( f.Flags.Contains( "exec" ) && IsA( c, "inventory" ) )
                {
                    if( Uses( f, "nm_standalone" ) || IsForOffline( f ) ) continue;
                    // The compiler only takes the ones that are new in this class, and not the ones in a state
                    bool isNew = c.Functions.Any( x => x.State == null && x.Name == f.Name ) && FindFunction( ParentOf( c ), f.Name ) == null;
                    var exec = Report( findings, "exec-does-nothing", Severity.Hint, c, f.Pos, f.Name.Length,
                        $"{f.Name} is an exec function in an actor that clients only have a copy of, and it isn't simulated or replicated. Typing or binding it does nothing online.",
                        isNew && IsUnreal3 ? $"Call a reliable server function from it. Or make it simulated if the client should run it."
                        : isNew ? $"replication {{ reliable if (Role < ROLE_Authority) {f.Name}; }} sends it to the server. Or make it simulated if the client should run it."
                            : "Make it simulated if the client should run it. If it's for the server, call a new replicated function from it." );
                    exec.CanReplicate = isNew && !IsUnreal3;
                    continue;
                }
                // Clients don't follow the server into the state, they stay with what they had
                if( (InState( f ) & Sides.Client) == 0 || IsA( c, "pawn" ) && IsDying( f ) ) continue;
                var parent = FindFunction( ParentOf( c ), f.Name, f.State );
                if( parent == null || !parent.IsSimulated || parent.IsEmpty ) continue;
                if( (_Runs[parent] & Sides.Client) == 0 || NotForClients.Contains( f.Name.ToLowerInvariant() ) ) continue;
                // It ends itself on a client, or the server's explosion gets sent, so this one is meant to be for the server
                if( !DoesSomething( f ) || c.NamesUsed.Contains( "btearoff" ) || _Spawns.Any( s => s.In == f && IsNetworked( s.Class ) ) ) continue;
                // Losing the damage on a client is fine, the server does that. Losing what you see and hear isn't.
                bool shows = (IsVisible( f, c ) || IsVisible( parent, c )) && !IsUnused( c );
                if( !shows && !_AccessesIn[parent].Any( a => a.IsWrite && (_Sides[parent.Owner][a.Token] & Sides.Client) != 0 ) ) continue;
                // A timer that nobody starts doesn't help
                var starter = f.Name.Equals( "timer", StringComparison.OrdinalIgnoreCase )
                    ? c.Functions.FirstOrDefault( x => !x.IsStateCode && !x.IsSimulated && StartEvents.Contains( x.Name.ToLowerInvariant() ) && Uses( x, "settimer" ) ) : null;
                Report( findings, "lost-simulated", shows ? Severity.Warning : Severity.Hint, c, f.Pos, f.Name.Length,
                    $"{f.Name} is simulated in {Display( parent.Owner )} but not here, so clients run neither version of it.",
                    "Put simulated in front of it"
                    + (starter != null ? $", and in front of {starter.Name}, which starts it" : "") + ". "
                    + "Look at the values it uses first, clients only have what was sent to them. "
                    + (Uses( f, "game" ) ? "Keep what uses Level.Game behind Role == ROLE_Authority, clients don't have that." : "If only the server should run it, check Role == ROLE_Authority inside.") );
            }
        }

        private static readonly HashSet<string> Visible = new HashSet<string>
        {
            "spawn", "playanim", "loopanim", "tweenanim", "playownedsound", "setdrawscale", "setdrawscale3d", "setstaticmesh", "linkmesh", "skins",
            "bhidden", "attachtobone", "setbonescale", "setbonerotation", "overlaymaterial", "setoverlaymaterial", "kill", "lighttype", "bdynamiclight", "settimer"
        };

        // The server does the damage and counts the ammo, and only the server resets a round
        private static readonly HashSet<string> NotForClients = new HashSet<string> { "reset", "consumeammo", "displaydebug", "hurtradius", "targetedhurtradius", "takedamage" };

        private bool IsVisible( ScriptFunction f, ScriptClass c )
        {
            for( int i = f.From; i < f.To; ++i )
            {
                if( !Visible.Contains( f.Owner.Tokens[i].Text ) || (_Sides[f.Owner][i] & Sides.Client) == 0 ) continue;
                if( !f.Owner.Tokens[i].Is( "settimer" ) ) return true;
                // Starting a timer that's for the server isn't something you'd miss
                var timer = FindFunction( c, "timer", f.State );
                if( timer != null && !timer.IsEmpty && (timer.IsSimulated || FindFunction( ParentOf( timer.Owner ), "timer", f.State ) is { IsSimulated: true, IsEmpty: false }) ) return true;
            }
            return false;
        }

        private static bool Uses( ScriptFunction f, string word )
        {
            for( int i = f.From; i < f.To; ++i ) if( f.Owner.Tokens[i].Is( word ) ) return true;
            return false;
        }

        /// <summary>A debug command that stops right away when you're online.</summary>
        private bool IsForOffline( ScriptFunction f )
        {
            var c = f.Owner;
            bool any = false;
            for( int i = f.From; i < f.To; ++i )
            {
                if( c.Tokens[i].Is( "if" ) && i + 1 < f.To && c.Tokens[i + 1].Is( "(" ) ) i = c.Close( i + 1 );
                else if( IsAssign( c.Tokens[i] ) || c.Tokens[i].Is( "(" ) )
                {
                    if( _Sides[c][i] != Sides.Nowhere ) return false;
                    any = true;
                }
            }
            return any;
        }

        /// <summary>Would it call or change anything on a client if clients ran it?</summary>
        private bool DoesSomething( ScriptFunction f )
        {
            var tokens = f.Owner.Tokens;
            for( int i = f.From; i < f.To; ++i )
            {
                if( (_Sides[f.Owner][i] & Sides.Client) == 0 || tokens[i].Is( "if" ) ) continue;
                if( IsAssign( tokens[i] ) || i > f.From && tokens[i].Is( "(" ) && tokens[i - 1].Kind == TokenKind.Word && !tokens[i - 1].Is( "if" ) && !tokens[i - 1].Is( "return" ) ) return true;
            }
            return false;
        }

        // Moves the camera or draws the screen. A listen host does that for its own player only
        private static bool IsView( ScriptFunction f ) =>
            ViewWords.Any( w => f.Name.IndexOf( w, StringComparison.OrdinalIgnoreCase ) >= 0 );
        private static readonly string[] ViewWords = { "camera", "calcview", "calcbehindview", "calcfirstperson", "render", "draw", "hud", "canvas" };

        /// <summary>What stands in the way of a new line in the replication block.</summary>
        private string AlsoNeeds( ScriptClass c, bool isLate )
        {
            if( Chain( c ).SelectMany( x => x.Functions ).Any( SwitchesOff ) ) return $" That's not enough by itself, {Display( c )} sets its own RemoteRole to ROLE_None.";
            return isLate && Default( c, "bnettemporary" ) == "true" ? $" {Display( c )} also needs bNetTemporary=False, or clients only get what it was at the start." : "";
        }

        private static bool SwitchesOff( ScriptFunction f )
        {
            var t = f.Owner.Tokens;
            for( int i = f.From; i + 2 < f.To; ++i )
            {
                if( t[i].Is( "remoterole" ) && t[i + 1].Is( "=" ) && t[i + 2].Is( "role_none" ) && (i == 0 || !t[i - 1].Is( "." )) ) return true;
            }
            return false;
        }

        /// <summary>Often the clients were meant to fill it in themselves.</summary>
        private string LostSimulated( ScriptFunction f, bool canSend = true )
        {
            if( f.IsStateCode || f.IsSimulated || f.IsStatic || DirectionOf( f ) != Direction.None || !IsNetworked( f.Owner ) || IsAutonomous( f.Owner ) ) return null;
            var parent = FindFunction( ParentOf( f.Owner ), f.Name, f.State );
            if( parent != null && parent.IsSimulated && !parent.IsEmpty && parent.Owner.Name != "actor" )
            {
                return $"{f.Name} is simulated in {Display( parent.Owner )} but not in {Display( f.Owner )}. With simulated in front of it clients set this themselves{(canSend ? ", or send it with a replication block" : "")}.";
            }
            string name = f.Name.ToLowerInvariant();
            return name != "reset" && StartEvents.Contains( name )
                ? $"Put simulated in front of {f.Name} in {Display( f.Owner )} and clients set this themselves.{(canSend ? " If only the server can know the value, send it with a replication block." : "")}" : null;
        }

        /// <summary>AccuracyScale = WRep.AccuracyScale, and WRep is replicated.</summary>
        private bool IsFromServer( Access a )
        {
            var tokens = a.In.Owner.Tokens;
            int i = a.Token + 1;
            while( i < a.In.To && !tokens[i].Is( "=" ) && !tokens[i].Is( ";" ) ) ++i;
            for( ; i < a.In.To && !tokens[i].Is( ";" ); ++i )
            {
                if( tokens[i].Kind == TokenKind.Word && !tokens[i - 1].Is( "." ) && FindReplicated( a.In.Owner, tokens[i].Text ) is { } r && r.Direction == Direction.ToClient && FindVar( a.In.Owner, tokens[i].Text ) != null ) return true;
            }
            return false;
        }

        /// <summary>if( Trail != None ) Trail.Destroy(); is fine if there never was one.</summary>
        private static bool IsCleanup( Access a )
        {
            var t = a.In.Owner.Tokens;
            string name = a.Var.Name.ToLowerInvariant();
            int i = a.Token + 1;
            if( i + 4 < t.Length && t[i].Is( "!=" ) && t[i + 1].Is( "none" ) && t[i + 2].Is( ")" ) )
            {
                i += t[i + 3].Is( "{" ) ? 4 : 3;
                if( i >= t.Length || !t[i].Is( name ) ) return false;
                ++i;
            }
            return i + 1 < t.Length && t[i].Is( "." ) && (t[i + 1].Is( "destroy" ) || t[i + 1].Is( "kill" ) || t[i + 1].Is( "btearoff" ));
        }

        /// <summary>The player sends their own setting to the server, that's the other way round.</summary>
        private bool IsSetting( ScriptVar v ) =>
            (v.Flags.Contains( "config" ) || v.Flags.Contains( "globalconfig" )) && _Writes.TryGetValue( v, out var writes ) && writes.Any( a => !a.In.IsStateCode && DirectionOf( a.In ) == Direction.ToServer );

        /// <summary>A flag that goes on and off again within one call has nothing to tell the others.</summary>
        private bool IsSwitch( ScriptVar v )
        {
            if( v.Type != "bool" || !_Writes.TryGetValue( v, out var writes ) ) return false;
            foreach( var g in writes.GroupBy( a => a.In ) )
            {
                var tokens = g.Key.Owner.Tokens;
                int first = g.Min( a => a.Token ), last = g.Max( a => a.Token );
                if( first == last || !tokens[first + 2].Is( "true" ) || !tokens[last + 2].Is( "false" ) ) return false;
                // if( X ) bOn = true; else bOn = false; isn't one
                for( int i = first, depth = 0; i < last; ++i )
                {
                    if( tokens[i].Is( "{" ) ) ++depth;
                    if( tokens[i].Is( "}" ) && --depth < 0 || depth == 0 && tokens[i].Is( "else" ) ) return false;
                }
            }
            return true;
        }

        /// <summary>Who gets to every line that uses a variable or calls a function, for --explain.</summary>
        public IEnumerable<string> Explain( string className, string name )
        {
            string Who( Sides s ) => s == Sides.Nowhere ? "nobody" : s == Sides.Both ? "everybody" : string.Join( ", ", new[]
            {
                (Sides.Dedicated, "dedicated server"), (Sides.Host, "player who hosts"), (Sides.Owner, "client of the player who owns it"), (Sides.Others, "other clients")
            }.Where( x => (s & x.Item1) != 0 ).Select( x => x.Item2 ) );
            string Line( ScriptFunction f, int token ) => $"{f.Owner.Path}({f.Owner.LineOf( f.Owner.Tokens[token].Pos )}): {f.Title}";
            bool Fits( ScriptClass c, string n ) => c.Name.Equals( className, StringComparison.OrdinalIgnoreCase ) && n.Equals( name, StringComparison.OrdinalIgnoreCase );

            foreach( var v in _Loaded.SelectMany( c => c.Vars.Values ).Where( v => Fits( v.Owner, v.Name ) ) )
            {
                var sent = FindReplicated( v.Owner, v.Name.ToLowerInvariant() );
                yield return $"{v.Name}: {(sent == null ? "isn't sent" : sent.Direction == Direction.ToClient ? "sent to clients" : "sent to the server")}, can have something in it on: {Who( Possible( v ) )}";
                foreach( var a in _Accesses.Where( a => a.Var == v ) )
                {
                    yield return $"  {Line( a.In, a.Token )} {(a.IsWrite ? a.IsRead ? "changes" : "sets" : "reads")} it on: {Who( a.IsWrite ? SideAt( a ) : ReadAt( a ) )}{(a.IsWrite && !IsLate( a ) ? " (at the start)" : "")}";
                }
            }
            foreach( var f in _Loaded.SelectMany( c => c.Functions ).Where( f => Fits( f.Owner, f.Name ) ) )
            {
                yield return $"{f.Title}: runs on {Who( _Runs.TryGetValue( f, out var runs ) ? runs : CanRun( f ) )}, replicated: {DirectionOf( f )}";
                foreach( var call in _CallsOf[f] ) yield return $"  {Line( call.In, call.Token )} calls it on: {Who( SideAt( call ) )}";
            }
        }

        private void CheckVariables( ICollection<ScriptClass> report, List<Finding> findings )
        {
            foreach( var group in _Accesses.GroupBy( a => a.Var ) )
            {
                var v = group.Key;
                if( !report.Contains( v.Owner ) ) continue;
                if( IsSwitch( v ) || IsSetting( v ) || IsEngineVar( v ) || !IsNetworked( v.Owner ) || v.Flags.Contains( "native" ) || v.Flags.Contains( "localized" ) || v.Flags.Contains( "input" ) ) continue;
                // Clients don't have what's in it, so sending it wouldn't help
                if( Find( v.Type ) is { } type && _Exists.TryGetValue( type, out var exists ) && (exists & Sides.Client) == 0 ) continue;
                string name = v.Name.ToLowerInvariant();
                var replicated = FindReplicated( v.Owner, name );

                Access serverWrite = null, clientWrite = null, serverRead = null, laterWrite = null, clientLater = null;
                Sides readers = Sides.Nowhere, writers = Sides.Nowhere;
                bool comesAlong = false;
                foreach( var a in group )
                {
                    var side = SideAt( a );
                    if( side == Sides.Nowhere ) continue;
                    if( a.IsWrite )
                    {
                        if( (side & Sides.Server) != 0 ) serverWrite = serverWrite ?? a;
                        if( (side & Sides.Client) != 0 ) clientWrite = clientWrite ?? a;
                        if( (side & Sides.Client) != 0 && IsFromServer( a ) ) comesAlong = true;
                        writers |= side & Sides.Client;
                        // Both sides often fill something in at the start, what counts then is who changes it later
                        if( !IsLate( a ) ) continue;
                        if( IsServer( side ) ) laterWrite = laterWrite ?? a;
                        if( (side & Sides.Client) != 0 ) clientLater = clientLater ?? a;
                    }
                    if( a.IsRead && !IsCleanup( a ) )
                    {
                        side = ReadAt( a );
                        if( side.HasFlag( Sides.Dedicated ) && !IsView( a.In ) ) serverRead = serverRead ?? a;
                        readers |= side & Sides.Client;
                    }
                }

                // The server sends it in something else and the client takes it back out
                if( comesAlong ) continue;

                bool onlyAtStart = clientWrite != null && clientLater == null && laterWrite != null;
                if( onlyAtStart ) serverWrite = laterWrite;
                // The clients that use it but never set it themselves
                var missing = readers & ~(onlyAtStart ? Sides.Nowhere : writers) & Audience( v.Owner );
                // Only the pawns and their guns split up like that, a menu that reads a ReplicationInfo is always about its own player
                bool forOthers = !onlyAtStart && writers != Sides.Nowhere;
                if( forOthers && !IsA( v.Owner, "pawn", "inventoryattachment" ) ) missing = Sides.Nowhere;
                var clientRead = group.Where( x => x.IsRead && !IsCleanup( x ) && (ReadAt( x ) & missing) != 0 && (!forOthers || !x.IsForeign) )
                    .OrderBy( x => ReadAt( x ).HasFlag( Sides.Dedicated ) || IsUnused( x.In ) ).FirstOrDefault();
                if( serverWrite != null && clientRead != null && replicated == null )
                {
                    // The C++ code may set it on both sides
                    var sure = !onlyAtStart && !v.Owner.IsNative && !IsUnused( v.Owner ) && !ReadAt( clientRead ).HasFlag( Sides.Dedicated ) && !IsDebug( clientRead.In ) && !IsUnused( clientRead.In ) && !IsOffline( clientRead.In.Owner );
                    string who = forOthers ? "the clients of the other players" : "clients";
                    string see = onlyAtStart ? "Online players only see what it was at the start"
                        : forOthers ? "The other players only see its default value" : "Online players only see its default value";
                    var f = Report( findings, "needs-replication", sure ? Severity.Warning : Severity.Hint, v.Owner, v.Pos, v.Name.Length,
                        $"{v.Name} is set on the server ({Place( serverWrite )}) and used on {who} ({Place( clientRead )}), but it's never sent. {see}.",
                        LostSimulated( serverWrite.In, !v.IsDynamicArray )
                            ?? (v.IsDynamicArray ? "Dynamic arrays can't be replicated. Use a fixed size array, or send the entries with a replicated function."
                            : $"replication {{ {(IsUnreal3 ? "" : "reliable ")}if (bNetDirty && Role == ROLE_Authority) {v.Name}; }}" + AlsoNeeds( v.Owner, IsLate( serverWrite ) )) );
                    f.CanReplicate = !v.IsDynamicArray;
                    f.Related.Add( (serverWrite.In.Owner, Pos( serverWrite ), "The server sets it here") );
                    f.Related.Add( (clientRead.In.Owner, Pos( clientRead ), "Clients use it here") );
                }
                else if( clientWrite != null && serverWrite == null && serverRead != null && replicated == null
                    && IsA( v.Owner, "playercontroller", "pawn", "inventory" ) && !v.Flags.Contains( "config" ) && !v.Flags.Contains( "globalconfig" )
                    && Find( v.Type ) == null && !IsView( clientWrite.In ) && !_CallsIn[clientWrite.In].Any( x => x.Target != null && DirectionOf( x.Target ) == Direction.ToServer ) )
                {
                    var sure = IsServer( ReadAt( serverRead ) );
                    var f = Report( findings, "needs-server-function", sure ? Severity.Warning : Severity.Hint, v.Owner, v.Pos, v.Name.Length,
                        $"{v.Name} is only set on the player's own game ({Place( clientWrite )}), but the server uses it too ({Place( serverRead )}). The server never hears about the change.",
                        IsUnreal3 ? $"Send it with a function: reliable server function ServerSet{v.Name}(...)" : $"Send it with a function: reliable if (Role < ROLE_Authority) ServerSet{v.Name};" );
                    f.Related.Add( (clientWrite.In.Owner, Pos( clientWrite ), "The client sets it here") );
                    f.Related.Add( (serverRead.In.Owner, Pos( serverRead ), "The server uses it here") );
                }
            }
        }

        /// <summary>Empty, and in the classes below it too.</summary>
        private bool IsStub( ScriptFunction f ) =>
            f.IsEmpty && !_Family[f.Owner].Any( c => c != f.Owner && c.Functions.Any( x => !x.IsEmpty && x.Name.Equals( f.Name, StringComparison.OrdinalIgnoreCase ) ) );

        /// <summary>Functions in a state are looked up while the game runs, one of those may do it.</summary>
        private bool HasStateVersion( Call call, Sides side ) =>
            _Named[call.Name].Any( x => x.State != null && Related( x.Owner, call.On ?? call.In.Owner ) && (CanRun( x ) & side) != 0 );

        /// <summary>Actor.TakeDamage doesn't run on clients, but the one of a Pawn does.</summary>
        private bool HasClientVersion( ScriptFunction f ) =>
            _Family[f.Owner].Any( c => c != f.Owner && FindFunction( c, f.Name ) is { } x && x.Owner == c && (CanRun( x ) & Sides.Client) != 0 );

        /// <summary>It may well be one that this client spawned itself, and those run everything.</summary>
        private bool ClientsMake( ScriptClass c ) => c != null && c.Name != "actor" && _Family[c].Append( c ).Any( x => _SpawnsOf[x].Any( s => (SideAt( s.In, s.Token ) & Sides.Client) != 0 ) );

        private static int Pos( Access a ) => a.In.Owner.Tokens[a.Token].Pos;
        private static string Place( Access a ) => $"{Display( a.In.Owner )}.{a.In.Title}, line {a.In.Owner.LineOf( Pos( a ) )}";

        /// <summary>ServerThis() and ClientThat() that somebody forgot to put in a replication block.</summary>
        private void CheckNames( ScriptClass c, List<Finding> findings )
        {
            if( !IsA( c, Owned ) && !HasOwner( c ) || !IsNetworked( c ) ) return;
            foreach( var f in c.Functions )
            {
                if( f.IsStateCode || f.State != null || f.IsNative || f.IsStatic || IsStub( f ) || f.Flags.Contains( "event" ) || DirectionOf( f ) != Direction.None ) continue;
                bool toServer = f.Name.StartsWith( "Server" ) && f.Name.Length > 6 && char.IsUpper( f.Name[6] );
                bool toClient = f.Name.StartsWith( "Client" ) && f.Name.Length > 6 && char.IsUpper( f.Name[6] );
                if( !toServer && !toClient || IsEngineEvent( f ) || FindFunction( ParentOf( c ), f.Name ) != null ) continue;
                var from = toServer ? Sides.Client : Sides.Server;
                var call = _CallsOf[f].Where( x => (SideAt( x ) & from) != 0 && (toClient || !SideAt( x ).HasFlag( Sides.Dedicated )) ).OrderBy( x => SideAt( x ).HasFlag( Sides.Dedicated ) == toClient ? 0 : 1 ).FirstOrDefault();
                // The server gets there too, so it does it by itself
                if( call == null ) continue;
                // Clients call it themselves, so it's just the name
                if( toClient && _CallsOf[f].Any( x => (SideAt( x ) & Sides.Client) != 0 ) ) continue;
                var finding = Report( findings, "not-in-block", toServer && (SideAt( call ) & ~from) == 0 ? Severity.Warning : Severity.Hint, c, f.Pos, f.Name.Length,
                    $"{f.Name} sounds like it runs on the {(toServer ? "server" : "player's own game")}, but it {(IsUnreal3 ? $"doesn't say {(toServer ? "server" : "client")} in front of function" : "isn't in a replication block")}. {(toServer && CanRun( f ) == Sides.Server ? "Clients that call it get nothing" : SideAt( call ) == Sides.Host ? "Only a player who hosts the game gets there, online players never run it" : "It runs wherever it's called")}.",
                    IsUnreal3 ? $"reliable {(toServer ? "server" : "client")} function {f.Name}"
                    : $"replication {{ reliable if ({(toServer ? "Role < ROLE_Authority" : "Role == ROLE_Authority")}) {f.Name}; }}" );
                finding.CanReplicate = !IsUnreal3;
                finding.Related.Add( (call.In.Owner, call.In.Owner.Tokens[call.Token].Pos, "Called here") );
                _Forgotten.Add( f );
            }
        }

        private void CheckCalls( ICollection<ScriptClass> report, List<Finding> findings )
        {
            foreach( var call in _Calls )
            {
                var c = call.In.Owner;
                if( !report.Contains( c ) || call.Target == null || call.IsSuper ) continue;
                var side = SideAt( call );
                var token = c.Tokens[call.Token];
                var target = call.Target;
                var direction = DirectionOf( target );
                if( IsClient( side ) && direction == Direction.None && !target.IsSimulated && !_Forgotten.Contains( target ) && !HasStateVersion( call, side ) && (CanRun( target ) & side) == 0 && !IsStub( target )
                    && !(call.IsForeign && (HasClientVersion( target ) || ClientsMake( call.On ))) )
                {
                    bool serverDoesIt = _CallsOf[target].Any( x => (SideAt( x ) & Sides.Server) != 0 );
                    Report( findings, "call-does-nothing", IsUnused( call.In ) || serverDoesIt ? Severity.Hint : Severity.Warning, c, token.Pos, token.Length,
                        $"{Display( target.Owner )}.{target.Name} isn't simulated or replicated, so on a client this call does nothing. {(serverDoesIt ? "The server calls it from another line." : "Online only clients get to this line.")}",
                        _Whole.Contains( target.Owner ) ? $"Make {target.Name} simulated if clients should run it, or replicate it (Role < ROLE_Authority) if the server should."
                        : $"{Display( target.Owner )} is in another package, leave that one alone. Do the same thing in a simulated function of your own, or only call this on the server." );
                }
                else if( call.UsesResult && target.ReturnType != null
                    && (direction == Direction.ToServer && IsClient( side ) || direction == Direction.ToClient && IsServer( side )) )
                {
                    // With bNetDirty or the like in the condition it runs here as long as that's not true
                    var condition = FindReplicated( target.Owner, target.Name.ToLowerInvariant() )?.Condition;
                    bool always = condition == null || condition.Count <= 2;
                    Report( findings, "no-return-value", always ? Severity.Warning : Severity.Hint, c, token.Pos, token.Length,
                        $"{target.Name} runs on the other side{(always ? "" : " whenever its condition is true")}, and a replicated function never returns anything. This {(always ? "always" : "then")} gets 0, False or None.",
                        "Send the answer back with a second replicated function, or with a replicated variable." );
                }
            }

            foreach( var c in report )
            {
                foreach( var f in c.Functions )
                {
                    for( int i = f.From; i + 4 < f.To; ++i )
                    {
                        if( !c.Tokens[i].Is( "level" ) && !c.Tokens[i].Is( "worldinfo" ) || !c.Tokens[i + 1].Is( "." ) || !c.Tokens[i + 2].Is( "game" ) ) continue;
                        // Level.Game.X or DeathMatch(Level.Game).X
                        if( !c.Tokens[i + 3].Is( "." ) && !(c.Tokens[i + 3].Is( ")" ) && c.Tokens[i + 4].Is( "." )) ) continue;
                        // Level.Game.Class.Default works from None too, but still gives an Accessed None
                        if( !IsClient( SideAt( f, i ) ) || f.Flags.Contains( "exec" ) && IsA( c, "cheatmanager" ) ) continue;
                        // The ladder and profile menus only open in single player
                        if( IsA( c, "guicomponent", "guicontroller" ) && SinglePlayer.Any( c.Name.Contains ) ) continue;
                        Report( findings, "no-game-on-clients", IsA( c, "guicomponent", "guicontroller" ) || IsOffline( c ) ? Severity.Hint : Severity.Warning, c, c.Tokens[i + 2].Pos, 4,
                            $"Only the server has {c.Source.Substring( c.Tokens[i].Pos, c.Tokens[i].Length )}.Game. It's None for online players, so this gives an Accessed None.",
                            $"Use {c.Source.Substring( c.Tokens[i].Pos, c.Tokens[i].Length )}.GRI (the GameReplicationInfo), and put what clients need to know in there." );
                    }
                }
            }
        }

        private static readonly string[] SinglePlayer = { "sp_", "sptab", "tab_sp", "singleplayer", "draftteam", "tutorial", "instant", "iforce", "botconfig" };

        /// <summary>A = Spawn( class'NCSpark' ); A.RemoteRole = ROLE_SimulatedProxy;</summary>
        private static bool SetsRole( ScriptFunction f, int token )
        {
            var t = f.Owner.Tokens;
            if( token - 2 < f.From || !t[token - 1].Is( "=" ) ) return false;
            for( int i = token; i + 3 < f.To; ++i )
            {
                if( t[i].Is( t[token - 2].Text ) && t[i + 1].Is( "." ) && t[i + 2].Is( "remoterole" ) && t[i + 3].Is( "=" ) ) return true;
            }
            return false;
        }

        private void CheckSpawns( ICollection<ScriptClass> report, List<Finding> findings )
        {
            foreach( var (f, spawned, token, _) in _Spawns )
            {
                if( !report.Contains( f.Owner ) || !IsServer( SideAt( f, token ) ) || !IsA( spawned, Effects ) || IsNetworked( spawned ) ) continue;
                if( Default( spawned, "remoterole" ) == null ) continue;
                // An emitter with nothing in it only does the damage
                if( IsA( spawned, "emitter" ) && !Chain( spawned ).Any( x => x.Defaults.Keys.Any( k => k.StartsWith( "emitters" ) || k == "ambientsound" ) ) ) continue;
                // Often the listen host has a line of its own and the clients do it in PostNetReceive
                if( _SpawnsOf[spawned].Any( s => Related( s.In.Owner, f.Owner ) && (SideAt( s.In, s.Token ) & Sides.Client) != 0 ) ) continue;
                if( SetsRole( f, token ) ) continue;
                var t = f.Owner.Tokens[token];
                bool forHost = (SideAt( f, token ) & Sides.Dedicated) == 0;
                Report( findings, "effect-only-on-server", IsUnused( f ) || IsUnused( f.Owner ) ? Severity.Hint : Severity.Warning, f.Owner, t.Pos, t.Length,
                    forHost ? $"Only somebody who plays offline or hosts the game gets this {Display( spawned )}. Online players never see it."
                        : $"Only the server spawns this {Display( spawned )}, and its RemoteRole is ROLE_None. Online players never see it.",
                    $"Spawn it in a simulated function that clients run too, or give {Display( spawned )} RemoteRole=ROLE_SimulatedProxy." );
            }
        }

        #endregion
    }
}
