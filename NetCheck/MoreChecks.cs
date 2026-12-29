#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;

namespace NetCheck
{
    // The rules about how the engine sends things.
    public partial class NetChecker
    {
        // Actor and Pawn have their own C++ code for these, it doesn't care about bNetDirty
        private static bool IsEngineVar( ScriptVar v ) => v.Name == "OldName" || v.Owner.Name != v.Owner.Parent && (v.Owner.Name == "actor" || v.Owner.Name == "pawn" || v.Owner.Name == "levelinfo");

        private void CheckTraffic( ScriptClass c, List<Finding> findings )
        {
            if( c.Replicated.Count > 0 && IsA( c, "object" ) && !IsA( c, "actor" ) )
            {
                var r = c.Replicated.Values.First();
                Report( findings, "not-an-actor", Severity.Error, c, r.Pos, r.Name.Length,
                    $"{Display( c )} isn't an Actor, so nothing in its replication block is ever sent.",
                    "Put it in the actor that uses this object, like the Weapon of a WeaponFire." );
            }
            if( !IsA( c, "actor" ) ) return;

            foreach( var pair in c.Replicated )
            {
                var r = pair.Value;
                var f = c.Functions.FirstOrDefault( x => !x.IsStateCode && x.State == null && x.Name.Equals( r.Name, StringComparison.OrdinalIgnoreCase ) );
                if( f != null )
                {
                    CheckParams( c, f, findings );
                    if( r.Direction == Direction.ToClient && !MayHaveOwner( c ) && IsNetworked( c ) )
                    {
                        Report( findings, "no-owner", Severity.Hint, c, r.Pos, r.Name.Length,
                            $"A function only goes to the player who owns the actor, and nothing here gives a {Display( c )} an owner. The server runs {r.Name} itself.",
                            "If that's what it should do, take it out of the block. To tell all players something, replicate a variable." );
                        continue;
                    }
                    // UActorChannel::ReplicateActor resets bNetOwner and bNetDirty when it's done, functions are sent outside of it
                    string wrong = r.Direction == Direction.ToClient ? new[] { "bnetowner", "bnetinitial" }.FirstOrDefault( r.Condition.Contains ) : null;
                    if( wrong != null && !r.IsComplex && MayHaveOwner( c ) )
                    {
                        string name = wrong == "bnetowner" ? "bNetOwner" : "bNetInitial";
                        // UActorChannel::ReceivedBunch turns bNetOwner on when the player's game sends something for this actor
                        bool comesAndGoes = wrong == "bnetowner" && Chain( c ).Any( x => x.Replicated.Values.Any( o => o.Direction == Direction.ToServer ) );
                        Report( findings, "function-condition", comesAndGoes ? Severity.Hint : Severity.Warning, c, r.Pos, r.Name.Length,
                            comesAndGoes ? $"{r.Name} is a function, and the engine turns bNetOwner on and off while it sends and receives other things. The function gets lost now and then."
                            : $"{r.Name} is a function, and {name} is only set while the engine sends variables. The function is never sent.",
                            "Use Role == ROLE_Authority alone. A function only goes to the player who owns the actor anyway." );
                    }
                    continue;
                }

                if( !c.Vars.TryGetValue( pair.Key, out var v ) || r.Direction != Direction.ToClient ) continue;
                if( v.Flags.Contains( "config" ) || v.Flags.Contains( "globalconfig" ) )
                {
                    string value = Default( c, pair.Key );
                    if( Default( c, "bnettemporary" ) == "true" )
                    {
                        Report( findings, "zero-config", Severity.Hint, c, r.Pos, r.Name.Length,
                            $"{r.Name} is a config variable in an actor with bNetTemporary. The engine only sends what's different from the server's own defaults, and those come from its ini too. Clients keep what their own ini says.",
                            "Copy it to a normal variable on the server and replicate that one." );
                        continue;
                    }
                    if( value != null && value != "false" && value != "0" && value != "none" && !value.StartsWith( "\"" ) && value.Trim( '0', '.' ) != "" )
                    {
                        Report( findings, "zero-config", Severity.Hint, c, r.Pos, r.Name.Length,
                            $"{r.Name} is a config variable with the default {value}. The engine doesn't send a config variable that's 0, False or empty on the server, so clients keep what their own ini says.",
                            $"Copy it to a normal variable on the server and replicate that one." );
                    }
                }
            }

            foreach( var f in c.Functions )
            {
                if( f.IsStateCode || f.IsEmpty || f.IsNative || f.IsStatic ) continue;
                string name = f.Name.ToLowerInvariant();
                // The client keyword of UE3 makes a function simulated by itself
                if( DirectionOf( f ) == Direction.ToClient && MayHaveOwner( c ) && !f.IsSimulated && !f.Flags.Contains( "client" ) && !IsAutonomous( c ) && IsNetworked( c ) )
                {
                    Report( findings, "needs-simulated", Severity.Error, c, f.Pos, f.Name.Length,
                        $"The server sends {f.Name} to the client, but the client only runs simulated functions of a {Display( c )}. It arrives and gets skipped.",
                        "Put simulated in front of it. Only a PlayerController and the player's own Pawn can do without." );
                }
                if( name == "postnetreceive" && f.State == null && IsNetworked( c ) && !Notifies( c ) )
                {
                    Report( findings, "no-netnotify", Severity.Warning, c, f.Pos, f.Name.Length,
                        "The engine only calls PostNetReceive for actors with bNetNotify on, and nothing turns it on here.",
                        "Put bNetNotify=True in the defaultproperties." );
                }
                if( name == "timer" && f.IsSimulated && !IsDying( f ) && IsA( c, "pawn" ) && !IsA( c, "vehicle" ) )
                {
                    Report( findings, "pawn-timer", Severity.Hint, c, f.Pos, f.Name.Length,
                        "On a client the engine only runs Timer for the player's own pawn. The pawns of the other players and the bots only get Tick.",
                        "Count the time in a simulated Tick, or put the timer in another actor." );
                }
            }
        }

        private void CheckParams( ScriptClass c, ScriptFunction f, List<Finding> findings )
        {
            foreach( var p in f.Params.Where( p => p.IsDynamicArray || p.IsStaticArray ) )
            {
                Report( findings, "array-parameter", Severity.Error, c, f.Pos, f.Name.Length,
                    p.IsDynamicArray ? $"{p.Name} of {f.Name} is a dynamic array, it arrives empty."
                        : $"{p.Name} of {f.Name} is an array, only the first entry of it is sent.",
                    "Put the array in a struct with a fixed size and keep it small, one call has to fit in a packet of about 500 bytes. Or call the function once for each entry." );
            }
        }

        private bool Notifies( ScriptClass c ) => _Loaded.Any( x => Related( x, c ) && (x.Defaults.TryGetValue( "bnetnotify", out string on ) && on == "true" || SetsNetNotify( x )) );

        private static bool SetsNetNotify( ScriptClass c )
        {
            if( !c.NamesUsed.Contains( "bnetnotify" ) ) return false;
            for( int i = 0; i + 1 < c.Tokens.Length; ++i )
            {
                if( c.Tokens[i].Is( "bnetnotify" ) && c.Tokens[i + 1].Is( "=" ) ) return true;
            }
            return false;
        }

        private static readonly HashSet<string> AfterNet = new HashSet<string> { "postnetreceive", "postnetbeginplay" };
        private static readonly HashSet<string> BeforeNet = new HashSet<string> { "prebeginplay", "postbeginplay", "beginplay" };

        /// <summary>UT3 has ReplicatedEvent() instead of PostNetReceive(), and it does notice when a part of a struct changes.</summary>
        private bool IsUE3 => FindFunction( Find( "actor" ), "replicatedevent" ) != null;

        /// <summary>Clients have these from the map, with the values that the mapper gave them.</summary>
        private bool IsPlaced( ScriptClass c ) => Default( c, "bstatic" ) == "true" || Default( c, "bnodelete" ) == "true";

        private ReplicatedName SentToClients( Access a )
        {
            if( !IsA( a.Var.Owner, "actor" ) || !IsNetworked( a.Var.Owner ) && !IsNetworked( a.In.Owner ) ) return null;
            var r = FindReplicated( a.Var.Owner, a.Var.Name.ToLowerInvariant() );
            return r != null && r.Direction == Direction.ToClient ? r : null;
        }

        private void CheckSentValues( ICollection<ScriptClass> report, List<Finding> findings )
        {
            var writes = _Accesses.Where( a => a.IsWrite ).ToLookup( a => a.In );
            var told = new HashSet<(ScriptFunction, ScriptVar, string)>();
            // Clients that work it out themselves don't need it from the server
            var ownValues = new HashSet<ScriptVar>( _Accesses.Where( a => a.IsWrite ).GroupBy( a => a.Var )
                .Where( g => (g.Aggregate( Sides.Nowhere, ( all, a ) => all | SideAt( a ) ) & Audience( g.Key.Owner )) == Audience( g.Key.Owner ) ).Select( g => g.Key ) );
            // The ones that also look at it when the values are in
            var readLater = new HashSet<ScriptVar>( _Accesses.Where( a => a.IsRead && AfterNet.Contains( a.In.Name.ToLowerInvariant() ) ).Select( a => a.Var ) );
            // SetSize() right after Spawn() still makes it into the first packet
            var ownCalls = new HashSet<ScriptFunction>( _Calls.Where( x => !x.IsForeign && x.Target != null && !StartEvents.Contains( x.In.Name.ToLowerInvariant() ) ).Select( x => x.Target ) );
            foreach( var a in _Accesses )
            {
                var c = a.In.Owner;
                if( !report.Contains( c ) || IsEngineVar( a.Var ) ) continue;
                var side = SideAt( a );
                if( side == Sides.Nowhere ) continue;
                var r = SentToClients( a );
                if( r == null ) continue;
                var t = c.Tokens[a.Token];

                if( a.IsRead && !a.IsForeign && (side & Sides.Client) != 0 && !a.In.IsStateCode && BeforeNet.Contains( a.In.Name.ToLowerInvariant() )
                    && !readLater.Contains( a.Var ) && !IsPlaced( c )
                    // If the server doesn't know it yet either, both do the same
                    && _Writes.TryGetValue( a.Var, out var sets ) && sets.Any( w => !w.IsForeign && IsServer( SideAt( w ) ) && !_Late.Contains( w.In ) )
                    && !writes[a.In].Any( w => w.Var == a.Var && w.Token < a.Token && (SideAt( w ) & side & Sides.Client) != 0 ) && told.Add( (a.In, a.Var, "too-early") ) )
                {
                    Report( findings, "too-early", Severity.Warning, c, t.Pos, t.Length,
                        $"Clients run {a.In.Name} before the first values from the server are in, so {a.Var.Name} still has its default here.",
                        "Move this to PostNetBeginPlay, that one runs after the first values arrive." );
                }

                if( !a.IsWrite || (side & Sides.Server) == 0 ) continue;
                if( !IsUE3 && a.IsMember && IsLate( a ) && !a.Var.IsDynamicArray && Find( a.Var.Type ) == null && !a.Var.Type.StartsWith( "class<" )
                    && !writes[a.In].Any( w => !w.IsMember && w.IsForeign == a.IsForeign && SentToClients( w ) != null ) && told.Add( (a.In, a.Var, "struct-member") ) )
                {
                    Report( findings, "struct-member", Severity.Hint, c, t.Pos, t.Length,
                        $"The stock engine doesn't notice when only one part of {a.Var.Name} changes. Clients get it when something else in this actor changes too, or never.",
                        $"Change a copy and assign the whole thing: Temp = {a.Var.Name}; Temp.X = ...; {a.Var.Name} = Temp;" );
                }
                if( r.Condition.Contains( "bnetinitial" ) && !a.IsForeign && !a.In.IsStateCode && IsLate( a )
                    && !ownValues.Contains( a.Var ) && (ownCalls.Contains( a.In ) || IsEngineEvent( a.In )) && told.Add( (a.In, a.Var, "initial-only") ) )
                {
                    Report( findings, "initial-only", Severity.Hint, c, t.Pos, t.Length,
                        $"{a.Var.Name} is replicated with bNetInitial, so it's only sent when a client gets the actor for the first time. Clients that already have it never hear about this.",
                        "Set it before the actor is sent, or replicate it with bNetDirty instead." + AlsoNeeds( c, true ) );
                }
                if( !a.IsMember && a.Var.Type == "vector" && !ownValues.Contains( a.Var ) && IsDirection( c, AfterAssign( c, a.Token ), out _ ) )
                {
                    Report( findings, "rounded-vector", Severity.Warning, c, t.Pos, t.Length,
                        $"Vectors are sent as whole numbers. This is a direction with a length of 1, so clients get 0, 1 or -1 for each part.",
                        "Multiply it by 1000 before you send it and use Normal() on the other side, or send a rotator." );
                }
            }

            foreach( var call in _Calls )
            {
                var c = call.In.Owner;
                if( !report.Contains( c ) || call.Target == null || call.IsSuper || !IsA( call.Target.Owner, "actor" ) ) continue;
                var side = SideAt( call.In, call.Token );
                var direction = DirectionOf( call.Target );
                if( direction == Direction.ToServer && (side & Sides.Client) == 0 || direction == Direction.ToClient && (side & Sides.Server) == 0
                    || direction == Direction.None || direction == Direction.Unknown || side == Sides.Nowhere || c.Tokens.Length <= call.Token + 2 ) continue;
                int close = c.Close( call.Token + 1 );
                for( int i = call.Token + 2, p = 0; i < close; ++p )
                {
                    int end = i;
                    while( end < close && !c.Tokens[end].Is( "," ) ) end = c.Tokens[end].Is( "(" ) || c.Tokens[end].Is( "[" ) ? c.Close( end ) + 1 : end + 1;
                    if( p < call.Target.Params.Count && call.Target.Params[p].Type == "vector" && IsDirection( c, i, out int stop ) && stop == end )
                    {
                        var t = c.Tokens[i];
                        Report( findings, "rounded-vector", Severity.Warning, c, t.Pos, t.Length,
                            $"Vectors are sent as whole numbers. This is a direction with a length of 1, so {call.Target.Name} gets 0, 1 or -1 for each part.",
                            "Multiply it by 1000 before you send it and use Normal() on the other side, or send a rotator." );
                    }
                    i = end + 1;
                }
            }
        }

        private static int AfterAssign( ScriptClass c, int token )
        {
            int i = token + 1;
            while( i < c.Tokens.Length && c.Tokens[i].Is( "[" ) ) i = c.Close( i ) + 1;
            return i < c.Tokens.Length && c.Tokens[i].Is( "=" ) ? i + 1 : c.Tokens.Length;
        }

        /// <summary>Normal( ... ) or vector( ... ), and nothing after it.</summary>
        private static bool IsDirection( ScriptClass c, int i, out int end )
        {
            end = i;
            if( i + 1 >= c.Tokens.Length || !c.Tokens[i].Is( "normal" ) && !c.Tokens[i].Is( "vector" ) || !c.Tokens[i + 1].Is( "(" ) ) return false;
            end = c.Close( i + 1 ) + 1;
            return end < c.Tokens.Length && (c.Tokens[end].Is( ";" ) || c.Tokens[end].Is( "," ) || c.Tokens[end].Is( ")" ));
        }

        private void CheckOtherSpawns( ICollection<ScriptClass> report, List<Finding> findings )
        {
            var senders = new Dictionary<ScriptClass, List<Finding>>();
            foreach( var (f, spawned, token, _) in _Spawns )
            {
                if( !report.Contains( f.Owner ) || SideAt( f, token ) is var side && !((side & Sides.Client) != 0 && side.HasFlag( Sides.Dedicated )) || !IsNetworked( f.Owner ) || !IsNetworked( spawned ) || _Alone.Contains( f.Owner ) ) continue;
                // The server doesn't switch the guns of online players, their own game does
                if( IsA( f.Owner, "inventory" ) && (f.Name.Equals( "PutDown", StringComparison.OrdinalIgnoreCase ) || f.Name.Equals( "BringUp", StringComparison.OrdinalIgnoreCase )) ) continue;
                var t = f.Owner.Tokens[token];
                var twice = Report( findings, "spawns-twice", Severity.Hint, f.Owner, t.Pos, t.Length,
                    $"Clients run this too, and the server sends them its own {Display( spawned )}. They end up with two.",
                    $"Only spawn it on the server (Role == ROLE_Authority), or give {Display( spawned )} RemoteRole=ROLE_None if everybody makes their own." );
                var sender = Chain( spawned ).FirstOrDefault( x => x.Defaults.ContainsKey( "remoterole" ) );
                if( sender == null || !report.Contains( sender ) ) continue;
                if( !senders.TryGetValue( sender, out var list ) ) list = senders[sender] = new List<Finding>();
                list.Add( twice );
            }
            // A whole pack of effects with one parent that sends them all, that's one problem
            foreach( var pair in senders.Where( x => x.Value.Count > 10 ) )
            {
                var c = pair.Key;
                findings.RemoveAll( pair.Value.Contains );
                var one = Report( findings, "spawns-twice", Severity.Hint, c, c.NamePos, c.Name.Length,
                    $"The server sends every {Display( c )} to the clients, and in {pair.Value.Count} places clients spawn their own as well. They end up with two of each.",
                    "If clients should make their own, put RemoteRole=ROLE_None in the defaultproperties here, and spawn them on clients too where only the server does it now, or nobody sees those anymore." );
                one.CanReplicate = false;
                foreach( var x in pair.Value.OrderBy( x => x.Class.Path, StringComparer.OrdinalIgnoreCase ).ThenBy( x => x.Pos ).Take( 10 ) ) one.Related.Add( (x.Class, x.Pos, "One of them") );
            }

            foreach( var call in _Calls )
            {
                var c = call.In.Owner;
                if( call.Name != "getlocalplayercontroller" || !report.Contains( c ) ) continue;
                var side = SideAt( call );
                if( !IsServer( side ) || !side.HasFlag( Sides.Dedicated ) ) continue;
                int after = c.Close( call.Token + 1 ) + 1;
                if( after >= c.Tokens.Length || !c.Tokens[after].Is( "." ) ) continue;
                var t = c.Tokens[call.Token];
                Report( findings, "no-local-player", Severity.Hint, c, t.Pos, t.Length,
                    "Only the server gets here, and a dedicated server has no local player. This is None there and gives an Accessed None.",
                    "Go through Level.ControllerList to reach the players, or do this on the clients." );
            }
        }

        // ServerPackages in the ini of UT2004 and Killing Floor
        private static readonly HashSet<string> InTheIni = new HashSet<string>
        {
            "core", "editor", "engine", "fire", "gameplay", "gui2k4", "ipdrv", "uweb", "unrealgame", "xeffects", "xgame", "xinterface", "xpickups", "xvoting", "xweapons",
            "vehicles", "onslaught", "onslaughtfull", "onslaughtbp", "assaultbp", "bonuspack", "skaarjpack", "skaarjpack_rc", "ut2k4assault", "ut2k4assaultfull", "utclassic", "kfmod", "kfchar"
        };

        /// <summary>A mutator has to tell the server to send its package, or clients never get the actors in it.</summary>
        private void CheckPackages( ICollection<ScriptClass> report, List<Finding> findings )
        {
            if( FindVar( Find( "mutator" ), "baddtoserverpackages" ) == null ) return;
            foreach( var package in _Loaded.GroupBy( c => c.Package, StringComparer.OrdinalIgnoreCase ) )
            {
                var mutators = package.Where( c => IsA( c, "mutator" ) && c.Name != "mutator" ).ToList();
                // The package of the game type is sent by itself
                if( mutators.Count == 0 || InTheIni.Contains( package.Key.ToLowerInvariant() ) || package.Any( c => IsA( c, "gameinfo" ) ) || mutators.Any( c => Default( c, "baddtoserverpackages" ) == "true" ) ) continue;
                var sent = package.FirstOrDefault( c => IsNetworked( c ) && !IsServerOnly( c ) );
                if( sent == null ) continue;
                var m = mutators.FirstOrDefault( report.Contains );
                if( m == null ) continue;
                Report( findings, "not-in-packages", Severity.Hint, m, m.NamePos, m.Name.Length,
                    $"Clients need {Display( sent )} from this package, but no mutator in it has bAddToServerPackages on. Without that, or a ServerPackages line in the server's ini, they never get it.",
                    "Put bAddToServerPackages=True in the defaultproperties of the mutator." );
            }
        }
    }
}
