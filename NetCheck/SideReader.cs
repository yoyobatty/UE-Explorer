#nullable disable
using System;

namespace NetCheck
{
    [Flags]
    public enum Sides
    {
        Nowhere = 0, Dedicated = 1,
        /// <summary>Someone who plays on their own listen server.</summary>
        Host = 2,
        /// <summary>The client of the player that the actor belongs to.</summary>
        Owner = 4,
        /// <summary>Everybody else's.</summary>
        Others = 8,
        Server = Dedicated | Host, Client = Owner | Others, Both = Server | Client
    }

    /// <summary>
    /// Works out for each token of a function if the server, the clients or both get there,
    /// from checks like Role == ROLE_Authority and Level.NetMode != NM_Client.
    /// </summary>
    public class SideReader
    {
        private readonly ScriptClass _Class;
        private readonly Token[] _Tokens;
        private readonly Sides[] _Sides, _Matters;
        private readonly Func<int, Sides> _CanBeSet;

        /// <param name="matters">Gets who cares what the value at a token is. With X &amp;&amp; Role == ROLE_Authority a client reads X too, but gets False either way.</param>
        /// <param name="canBeSet">Tells for the variable at a token who can have something else than 0, False or None in it.</param>
        public SideReader( ScriptClass scriptClass, Sides[] sides, Sides[] matters = null, Func<int, Sides> canBeSet = null )
        {
            _Class = scriptClass;
            _Tokens = scriptClass.Tokens;
            _Sides = sides;
            _Matters = matters ?? new Sides[sides.Length];
            _CanBeSet = canBeSet;
        }

        /// <summary>For a call, from and to this token: who can get True out of it, and who False.</summary>
        public Func<int, int, (Sides True, Sides False)?> Answer;

        /// <summary>What the function that was read gives back, when it's a bool.</summary>
        public Sides ReturnsTrue, ReturnsFalse;

        /// <summary>Everybody spawns their own, so Role is ROLE_Authority on a client too.</summary>
        public bool IsAlone;

        private bool At( int i, string text ) => i >= 0 && i < _Tokens.Length && _Tokens[i].Is( text );

        private void Mark( int from, int to, Sides sides )
        {
            for( ; from < to; ++from ) _Sides[from] = _Matters[from] = sides;
        }

        private bool IsLabel( int i ) => _Tokens[i].Kind == TokenKind.Word && At( i + 1, ":" ) && !_Tokens[i].Is( "default" );

        public void Read( int from, int to, bool isStateCode )
        {
            var sides = Sides.Both;
            while( from < to )
            {
                // GotoState can jump to a label in state code from anywhere
                if( isStateCode && IsLabel( from ) ) sides = Sides.Both;
                int next = Statement( from, to, ref sides );
                from = Math.Max( next, from + 1 );
            }
            // Without a return it gives False
            ReturnsFalse |= sides;
        }

        private int Statement( int i, int end, ref Sides sides )
        {
            if( i >= end ) return end;
            if( IsLabel( i ) ) return i + 2;
            var t = _Tokens[i];
            if( t.Is( "{" ) )
            {
                int close = Math.Min( _Class.Close( i ), end );
                for( int k = i + 1; k < close; ) k = Math.Max( Statement( k, close, ref sides ), k + 1 );
                return close + 1;
            }

            if( t.Is( "if" ) && At( i + 1, "(" ) )
            {
                int close = _Class.Close( i + 1 );
                var condition = Condition( i + 2, close, sides );
                var then = condition.True;
                int next = Statement( close + 1, end, ref then );
                var other = condition.False;
                if( next < end && At( next, "else" ) ) next = Statement( next + 1, end, ref other );
                sides = then | other;
                return next;
            }

            if( (t.Is( "while" ) || t.Is( "for" ) || t.Is( "switch" )) && At( i + 1, "(" ) )
            {
                int close = _Class.Close( i + 1 );
                var inside = sides;
                if( t.Is( "while" ) ) inside = Condition( i + 2, close, sides ).True;
                else Mark( i, close + 1, sides );
                if( t.Is( "switch" ) && At( close + 1, "{" ) )
                {
                    int stop = Math.Min( _Class.Close( close + 1 ), end );
                    for( int k = close + 2; k < stop; )
                    {
                        if( At( k, "case" ) || At( k, "default" ) && At( k + 1, ":" ) )
                        {
                            inside = sides;
                            while( k < stop && !_Tokens[k].Is( ":" ) ) ++k;
                            ++k;
                            continue;
                        }
                        k = Math.Max( Statement( k, stop, ref inside ), k + 1 );
                    }
                    return stop + 1;
                }
                return Statement( close + 1, end, ref inside );
            }

            if( t.Is( "foreach" ) )
            {
                int k = i + 1;
                // foreach Something(X).AllActors( ... ) statement
                while( k < end && !_Tokens[k].Is( ";" ) && !_Tokens[k].Is( "{" ) )
                {
                    if( !_Tokens[k].Is( "(" ) && !_Tokens[k].Is( "[" ) ) { ++k; continue; }
                    bool isCall = _Tokens[k].Is( "(" );
                    k = _Class.Close( k ) + 1;
                    if( isCall && !At( k, "." ) ) break;
                }
                Mark( i, k, sides );
                var inside = sides;
                return Statement( k, end, ref inside );
            }

            if( t.Is( "do" ) )
            {
                var inside = sides;
                int next = Statement( i + 1, end, ref inside );
                if( At( next, "until" ) && At( next + 1, "(" ) )
                {
                    int close = _Class.Close( next + 1 );
                    Condition( next + 2, close, sides );
                    next = close + 1;
                }
                return next;
            }

            int to = i;
            while( to < end && !_Tokens[to].Is( ";" ) ) to = _Tokens[to].Is( "(" ) || _Tokens[to].Is( "{" ) ? _Class.Close( to ) + 1 : to + 1;
            to = Math.Min( to, end );
            // return A && B needs the same care as an if
            if( t.Is( "return" ) )
            {
                _Sides[i] = sides;
                var returned = Condition( i + 1, to, sides );
                ReturnsTrue |= returned.True;
                ReturnsFalse |= returned.False;
            }
            else Mark( i, to, sides );
            if( t.Is( "return" ) || t.Is( "break" ) || t.Is( "continue" ) || t.Is( "stop" ) ) sides = Sides.Nowhere;
            return to + 1;
        }

        private const Sides LocalPlayer = Sides.Host | Sides.Owner;

        private bool Has( int from, int to, string word )
        {
            for( ; from < to; ++from ) if( At( from, word ) ) return true;
            return false;
        }

        private bool IsGame( int i ) => (At( i, "level" ) || At( i, "worldinfo" )) && At( i + 1, "." ) && At( i + 2, "game" );

        public (Sides True, Sides False) Condition( int from, int to, Sides sides )
        {
            if( from >= to ) return (sides, sides);
            foreach( string op in new[] { "||", "&&" } )
            {
                int start = from;
                Sides collected = Sides.Nowhere, rest = sides;
                for( int i = from; i <= to; ++i )
                {
                    if( i < to && (_Tokens[i].Is( "(" ) || _Tokens[i].Is( "[" )) ) { i = _Class.Close( i ); continue; }
                    if( i < to ? !_Tokens[i].Is( op ) : start == from ) continue;
                    var part = Condition( start, i, rest );
                    if( i < to ) _Sides[i] = sides;
                    collected |= op == "||" ? part.True : part.False;
                    rest = op == "||" ? part.False : part.True;
                    start = i + 1;
                }
                if( start == from ) continue;
                // A function in there still gets called, that's more than a value
                for( int i = from; i < to; ++i )
                {
                    if( i > from && _Tokens[i].Is( "(" ) && _Tokens[i - 1].Kind == TokenKind.Word ) i = _Class.Close( i );
                    else _Matters[i] &= rest;
                }
                return op == "||" ? (collected, rest) : (rest, collected);
            }

            Mark( from, to, sides );
            if( At( from, "(" ) && _Class.Close( from ) == to - 1 ) return Condition( from + 1, to - 1, sides );
            if( At( from, "!" ) )
            {
                var not = Condition( from + 1, to, sides );
                return (not.False, not.True);
            }

            // Bots on a dedicated server count as locally controlled too, but nobody means those
            if( At( to - 1, ")" ) && At( to - 2, "(" ) && to - 3 >= from && At( to - 3, "islocallycontrolled" ) ) return (sides & LocalPlayer, sides);
            if( Has( from, to, "getlocalplayercontroller" ) || At( from, "viewport" ) && At( from + 1, "(" ) )
            {
                int equals = from;
                while( equals < to && !At( equals, "==" ) && !At( equals, "!=" ) ) ++equals;
                bool isNone = At( from, "none" ) || At( to - 1, "none" );
                // Level.GetLocalPlayerController() == Instigator.Controller. Everybody but a dedicated server has one that isn't None
                var local = sides & (isNone && !At( from, "viewport" ) ? Sides.Host | Sides.Client : LocalPlayer);
                if( equals < to ) return At( equals, "!=" ) == isNone ? (local, sides) : (sides, local);
            }
            // Bot(Instigator.Controller) != None, clients have no bots
            if( (At( from, "bot" ) || At( from, "xbot" ) || At( from, "aicontroller" )) && At( from + 1, "(" ) && At( to - 1, "none" ) && At( to - 3, ")" ) )
            {
                if( At( to - 2, "!=" ) ) return (sides & Sides.Server, sides);
                if( At( to - 2, "==" ) ) return (sides, sides & Sides.Server);
            }
            // DeathMatch(Level.Game) != None, Level.Game.IsA('DeathMatch')
            if( IsGame( from + 2 ) && At( from + 1, "(" ) && At( from + 5, ")" ) && from + 8 == to && At( to - 1, "none" ) )
            {
                if( At( to - 2, "!=" ) ) return (sides & Sides.Server, sides);
                if( At( to - 2, "==" ) ) return (sides, sides & Sides.Server);
            }
            if( IsGame( from ) && At( from + 3, "." ) && At( from + 4, "isa" ) && At( from + 5, "(" ) && _Class.Close( from + 5 ) == to - 1 ) return (sides & Sides.Server, sides);
            // It's False on a dedicated server, unless the second parameter asks for it there too
            if( At( from, "effectisrelevant" ) && At( to - 1, ")" ) && At( to - 2, "false" ) && At( to - 3, "," ) ) return (sides & ~Sides.Dedicated, sides);

            if( _CanBeSet != null && _Tokens[from].Kind == TokenKind.Word )
            {
                if( from + 1 == to && At( from, "true" ) ) return (sides, Sides.Nowhere);
                if( from + 1 == to && At( from, "false" ) ) return (Sides.Nowhere, sides);
                if( from + 1 == to ) return (sides & _CanBeSet( from ), sides);
                if( from + 3 == to && At( from, "default" ) && At( from + 1, "." ) ) return (sides & _CanBeSet( from + 2 ), sides);
                if( from + 3 == to && (At( from + 2, "none" ) || At( from + 2, "0" )) )
                {
                    if( At( from + 1, "!=" ) || At( from + 1, ">" ) ) return (sides & _CanBeSet( from ), sides);
                    if( At( from + 1, "==" ) || At( from + 1, "<=" ) ) return (sides, sides & _CanBeSet( from ));
                }
            }

            for( int i = from + 1; i < to - 1; ++i )
            {
                if( _Tokens[i].Is( "(" ) ) { i = _Class.Close( i ); continue; }
                string op = _Tokens[i].Text;
                if( _Tokens[i].Kind != TokenKind.Symbol || op != "==" && op != "!=" && op != "<" && op != ">" && op != "<=" && op != ">=" ) continue;
                string left = _Tokens[i - 1].Text, right = _Tokens[to - 1].Text;
                if( i + 2 != to )
                {
                    // ROLE_Authority == Role, or Level.NetMode on the right
                    if( i != from + 1 || !left.StartsWith( "role_" ) && !left.StartsWith( "nm_" ) ) break;
                }
                if( left.StartsWith( "role_" ) || left.StartsWith( "nm_" ) )
                {
                    (left, right) = (right, left);
                    op = op.Replace( '<', '#' ).Replace( '>', '<' ).Replace( '#', '>' );
                }
                // An actor that's never sent is its own boss everywhere, but the Role of its Instigator still counts
                if( IsAlone && (left == "role" || left == "remoterole") && !At( i - 2, "." ) && !At( to - 2, "." ) ) break;
                var both = Compare( left, op, right, i >= 3 ? _Tokens[i - 3].Text : "" );
                return (sides & both.True, sides & both.False);
            }
            // if( !IsDebugModeAllowed() ) return;
            if( Answer != null && At( to - 1, ")" ) && Answer( from, to ) is { } answer ) return (sides & answer.True, sides & answer.False);
            return (sides, sides);
        }

        private static (Sides True, Sides False) Compare( string left, string op, string right, string before )
        {
            if( left == "game" && (before == "level" || before == "worldinfo") && right == "none" )
            {
                // Only the server has a GameInfo
                return op == "!=" ? (Sides.Server, Sides.Client) : op == "==" ? (Sides.Client, Sides.Server) : (Sides.Both, Sides.Both);
            }

            string[] order;
            Func<string, Sides> who;
            if( left == "role" || left == "remoterole" )
            {
                order = new[] { "role_none", "role_dumbproxy", "role_simulatedproxy", "role_autonomousproxy", "role_authority" };
                // The two are swapped on a client
                bool isRemote = left == "remoterole";
                who = x => x == "role_authority" != isRemote ? Sides.Server : x == "role_autonomousproxy" && !isRemote ? Sides.Owner : Sides.Client;
            }
            else if( left == "netmode" )
            {
                order = new[] { "nm_standalone", "nm_dedicatedserver", "nm_listenserver", "nm_client" };
                // Nothing has to be sent in a game without other players
                who = x => x == "nm_client" ? Sides.Client : x == "nm_dedicatedserver" ? Sides.Dedicated : x == "nm_listenserver" ? Sides.Host : Sides.Nowhere;
            }
            else return (Sides.Both, Sides.Both);

            int value = Array.IndexOf( order, right );
            if( value < 0 ) return (Sides.Both, Sides.Both);
            Sides yes = Sides.Nowhere, no = Sides.Nowhere;
            for( int i = 0; i < order.Length; ++i )
            {
                bool holds = op == "==" ? i == value : op == "!=" ? i != value : op == "<" ? i < value : op == ">" ? i > value : op == "<=" ? i <= value : i >= value;
                if( holds ) yes |= who( order[i] );
                else no |= who( order[i] );
            }
            return (yes, no);
        }
    }
}
