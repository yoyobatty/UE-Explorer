#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace NetCheck
{
    /// <summary>Just enough of a .u file to read its functions. UE Explorer has a whole library for this, but netcheck.exe has to stay one small file.</summary>
    public sealed class PackageFile
    {
        public sealed class Export
        {
            public int Index, Class, Super, Outer, Size, Offset;
            public uint Flags;
            public string Name;
        }

        public readonly string Path;
        public readonly byte[] Data;
        public readonly int Version, Licensee;
        public readonly string[] Names;
        public readonly List<Export> Exports = new List<Export>();
        private readonly List<(string Class, int Outer, string Name)> _Imports = new List<(string, int, string)>();
        private readonly Dictionary<string, Export> _ByPath = new Dictionary<string, Export>( StringComparer.OrdinalIgnoreCase );

        public string Name => System.IO.Path.GetFileNameWithoutExtension( Path );

        public PackageFile( string path )
        {
            Path = path;
            Data = File.ReadAllBytes( path );
            var r = new ByteReader( Data, 0 );
            uint tag = (uint)r.Int();
            // Red Orchestra and Killing Floor have C2 at the end
            if( tag != 0x9E2A83C1 && tag != 0x9E2A83C2 ) throw new InvalidDataException( $"{path} isn't an Unreal package." );
            int version = r.Int();
            Version = version & 0xFFFF;
            Licensee = version >> 16;
            if( Version < 100 || Version > 130 ) throw new InvalidDataException( $"{System.IO.Path.GetFileName( path )} is from another Unreal Engine." );
            r.Int();
            int names = r.Int(), namesAt = r.Int(), exports = r.Int(), exportsAt = r.Int(), imports = r.Int(), importsAt = r.Int();
            r.Pos = namesAt;
            Names = new string[names];
            for( int i = 0; i < names; ++i ) { Names[i] = r.String(); r.Int(); }
            r.Pos = importsAt;
            for( int i = 0; i < imports; ++i )
            {
                r.Index();
                string type = Names[r.Index()];
                int outer = r.Int();
                _Imports.Add( (type, outer, Names[r.Index()]) );
            }
            r.Pos = exportsAt;
            for( int i = 0; i < exports; ++i )
            {
                var e = new Export { Index = i + 1, Class = r.Index(), Super = r.Index(), Outer = r.Int(), Name = Names[r.Index()], Flags = (uint)r.Int(), Size = r.Index() };
                if( e.Size > 0 ) e.Offset = r.Index();
                Exports.Add( e );
            }
            foreach( var e in Exports.Where( e => ClassOf( e ) is "Function" or "State" or "Class" ) ) _ByPath[PathOf( e.Index )] = e;
        }

        public string NameOf( int index ) => index < 0 ? _Imports[-index - 1].Name : index > 0 ? Exports[index - 1].Name : "None";
        public string ClassOf( Export e ) => e.Class == 0 ? "Class" : NameOf( e.Class );
        public string ClassOf( int index ) => index < 0 ? _Imports[-index - 1].Class : ClassOf( Exports[index - 1] );
        public Export Find( string path ) => _ByPath.TryGetValue( path, out var e ) ? e : null;

        public string PathOf( int index )
        {
            var parts = new List<string>();
            for( int depth = 0; index != 0 && depth < 20; ++depth )
            {
                parts.Insert( 0, NameOf( index ) );
                index = index < 0 ? _Imports[-index - 1].Outer : Exports[index - 1].Outer;
            }
            return string.Join( ".", parts );
        }

        public void SkipStack( ByteReader r, Export e )
        {
            if( (e.Flags & 0x02000000) == 0 ) return;
            int node = r.Index();
            r.Index();
            r.Pos += 12;
            if( node != 0 ) r.Index();
        }

        public void SkipProperties( ByteReader r, int end )
        {
            while( r.Pos < end )
            {
                if( Names[r.Index()] == "None" ) break;
                int info = r.Byte(), type = info & 15, kind = info >> 4 & 7;
                if( type == 10 ) r.Index();
                int size = kind switch { 0 => 1, 1 => 2, 2 => 4, 3 => 12, 4 => 16, 5 => r.Byte(), 6 => r.Word(), _ => r.Int() };
                if( (info & 0x80) != 0 && type != 3 )
                {
                    int b = r.Byte();
                    if( (b & 0x80) != 0 ) r.Pos += (b & 0xC0) == 0x80 ? 1 : 3;
                }
                r.Pos += type == 3 ? 0 : size;
            }
        }

        /// <summary>The source that the package was made from. UCC puts it in there, unless somebody took it out.</summary>
        public string SourceOf( string className )
        {
            var e = Find( className );
            if( e == null ) return null;
            int text = new CompiledCode( this, e ).Text;
            if( text <= 0 ) return null;
            var t = Exports[text - 1];
            if( t.Size == 0 || (t.Flags & 0x02000000) != 0 ) return null;
            var r = new ByteReader( Data, t.Offset );
            SkipProperties( r, t.Offset + t.Size );
            r.Pos += 8;
            string source = r.String();
            return source.Length == 0 ? null : source;
        }
    }

    public sealed class ByteReader
    {
        private readonly byte[] _Data;
        public int Pos;

        public ByteReader( byte[] data, int pos ) { _Data = data; Pos = pos; }
        public int Byte() => _Data[Pos++];
        public int Word() { Pos += 2; return BitConverter.ToUInt16( _Data, Pos - 2 ); }
        public int Int() { Pos += 4; return BitConverter.ToInt32( _Data, Pos - 4 ); }
        public float Float() { Pos += 4; return BitConverter.ToSingle( _Data, Pos - 4 ); }

        public int Index()
        {
            int b = Byte(), v = b & 0x3F;
            bool negative = (b & 0x80) != 0, more = (b & 0x40) != 0;
            for( int shift = 6; more && shift <= 27; shift += 7 )
            {
                int c = Byte();
                v |= (c & (shift == 27 ? 0x1F : 0x7F)) << shift;
                more = (c & 0x80) != 0;
            }
            return negative ? -v : v;
        }

        public string String()
        {
            int n = Index(), bytes = n < 0 ? -2 * n : n;
            string s = (n < 0 ? Encoding.Unicode : Encoding.GetEncoding( 28591 )).GetString( _Data, Pos, bytes );
            Pos += bytes;
            return s.TrimEnd( '\0' );
        }
    }

    /// <summary>One step of the compiled code, with where it starts and ends in memory. Those are the numbers that the log prints.</summary>
    public sealed class CodeToken
    {
        public int Op, From, To, Value, Extra;
        public object Const;
        public readonly List<CodeToken> Kids = new List<CodeToken>();

        public IEnumerable<CodeToken> All()
        {
            yield return this;
            foreach( var kid in Kids ) foreach( var t in kid.All() ) yield return t;
        }
    }

    /// <summary>The compiled code of a function, state or class</summary>
    public sealed class CompiledCode
    {
        public const int Local = 0x00, Instance = 0x01, Default = 0x02, Return = 0x04, Switch = 0x05, Jump = 0x06, JumpIfNot = 0x07, Stop = 0x08, Assert = 0x09, Case = 0x0A,
            Nothing = 0x0B, Labels = 0x0C, GotoLabel = 0x0D, EatString = 0x0E, Let = 0x0F, DynArrayElement = 0x10, New = 0x11, ClassContext = 0x12, MetaCast = 0x13, LetBool = 0x14,
            EndParms = 0x16, Self = 0x17, Skip = 0x18, Context = 0x19, ArrayElement = 0x1A, Virtual = 0x1B, Final = 0x1C, IntConst = 0x1D, FloatConst = 0x1E, StringConst = 0x1F,
            ObjectConst = 0x20, NameConst = 0x21, RotationConst = 0x22, VectorConst = 0x23, ByteConst = 0x24, IntZero = 0x25, IntOne = 0x26, True = 0x27, False = 0x28, NativeParm = 0x29,
            NoObject = 0x2A, IntConstByte = 0x2C, BoolVariable = 0x2D, DynamicCast = 0x2E, Iterator = 0x2F, IteratorPop = 0x30, IteratorNext = 0x31, StructEqual = 0x32, StructNotEqual = 0x33,
            UnicodeConst = 0x34, StructMember = 0x36, DynArrayLength = 0x37, Global = 0x38, Cast = 0x39, DynArrayInsert = 0x40, DynArrayRemove = 0x41, DebugInfo = 0x42,
            DelegateCall = 0x43, DelegateProperty = 0x44, LetDelegate = 0x45, End = 0x47, Native = 0x100;

        public readonly PackageFile Package;
        public readonly PackageFile.Export Export;
        public readonly List<CodeToken> Statements = new List<CodeToken>();
        public readonly string Kind, Friendly;
        public readonly int Text, TextPos, Size, NativeIndex, EndsAt;
        public readonly uint Flags;
        private readonly ByteReader _R;
        private int _Memory;

        public CompiledCode( PackageFile package, PackageFile.Export export )
        {
            Package = package;
            Export = export;
            Kind = package.ClassOf( export );
            _R = new ByteReader( package.Data, export.Offset );
            package.SkipStack( _R, export );
            if( Kind != "Class" ) package.SkipProperties( _R, export.Offset + export.Size );
            _R.Index();
            _R.Index();
            Text = _R.Index();
            _R.Index();
            Friendly = package.Names[_R.Index()];
            if( package.Licensee >= 0x1A ) _R.Int();
            _R.Int();
            TextPos = _R.Int();
            Size = _R.Int();
            while( _Memory < Size ) Statements.Add( Next() );
            if( _Memory != Size ) throw new InvalidDataException( $"The code of {package.PathOf( export.Index )} doesn't add up." );
            if( Kind == "Function" )
            {
                NativeIndex = _R.Word();
                _R.Byte();
                Flags = (uint)_R.Int();
                if( (Flags & 0x40) != 0 ) _R.Word();
            }
            else if( Kind == "State" ) _R.Pos += 22;
            EndsAt = _R.Pos;
        }

        public IEnumerable<CodeToken> Tokens => Statements.SelectMany( s => s.All() );

        // On the disk names and objects are as short as they can be, in memory they take 4 bytes. The 64-bit builds count 4 too.
        private int Byte() { _Memory += 1; return _R.Byte(); }
        private int Word() { _Memory += 2; return _R.Word(); }
        private int Int() { _Memory += 4; return _R.Int(); }
        private float Float() { _Memory += 4; return _R.Float(); }
        private int Object() { _Memory += 4; return _R.Index(); }
        private string NameHere() { _Memory += 4; return Package.Names[_R.Index()]; }

        private void Kids( CodeToken t, int count ) { for( int i = 0; i < count; ++i ) t.Kids.Add( Next() ); }

        private void Arguments( CodeToken t )
        {
            for( var kid = Next(); kid.Op != EndParms; kid = Next() ) t.Kids.Add( kid );
            // Calls can have debug info behind them, from ucc make -debug
            if( _Memory < Size && Package.Data[_R.Pos] == DebugInfo && BitConverter.ToInt32( Package.Data, _R.Pos + 1 ) == 100 ) Next();
        }

        private CodeToken Next()
        {
            var t = new CodeToken { From = _Memory };
            int op = t.Op = Byte();
            if( op >= 0x60 )
            {
                t.Op = Native;
                t.Value = op >= 0x70 ? op : (op - 0x60) << 8 | Byte();
                Arguments( t );
                t.To = _Memory;
                return t;
            }
            switch( op )
            {
                case Nothing: case End: case EndParms: case IntZero: case IntOne: case True: case False: case NoObject: case Self: case IteratorPop: case Stop: case IteratorNext: break;
                case Local: case Instance: case Default: case NativeParm: case ObjectConst: t.Value = Object(); break;
                case BoolVariable: case DynArrayLength: case EatString: case Return: case GotoLabel: Kids( t, 1 ); break;
                case Let: case LetBool: case LetDelegate: case ArrayElement: case DynArrayElement: Kids( t, 2 ); break;
                case StructEqual: case StructNotEqual: t.Value = Object(); Kids( t, 2 ); break;
                case Context: case ClassContext: Kids( t, 1 ); Word(); Byte(); Kids( t, 1 ); break;
                case Virtual: case Global: t.Const = NameHere(); Arguments( t ); break;
                case Final: t.Value = Object(); Arguments( t ); break;
                case DelegateCall: t.Value = Object(); t.Const = NameHere(); Arguments( t ); break;
                case DynArrayInsert: case DynArrayRemove: Kids( t, 3 ); break;
                case New: Kids( t, 4 ); break;
                case Cast: case Switch: t.Value = Byte(); Kids( t, 1 ); break;
                case Jump: t.Value = Word(); break;
                case JumpIfNot: case Assert: case Skip: t.Value = Word(); Kids( t, 1 ); break;
                case Iterator: Kids( t, 1 ); t.Value = Word(); break;
                case Case: t.Value = Word(); if( t.Value != 0xFFFF ) Kids( t, 1 ); break;
                case IntConst: t.Value = Int(); break;
                case FloatConst: t.Const = Float(); break;
                case ByteConst: case IntConstByte: t.Value = Byte(); break;
                case StringConst: { var s = new StringBuilder(); for( int c = Byte(); c != 0; c = Byte() ) s.Append( (char)c ); t.Const = s.ToString(); break; }
                case UnicodeConst: { var s = new StringBuilder(); for( int c = Word(); c != 0; c = Word() ) s.Append( (char)c ); t.Const = s.ToString(); break; }
                case NameConst: case DelegateProperty: t.Const = NameHere(); break;
                case RotationConst: t.Const = $"rot({Int()},{Int()},{Int()})"; break;
                case VectorConst: t.Const = $"vect({Short( Float() )},{Short( Float() )},{Short( Float() )})"; break;
                case MetaCast: case DynamicCast: case StructMember: t.Value = Object(); Kids( t, 1 ); break;
                case Labels: { string n; do { n = NameHere(); Int(); } while( n != "None" ); break; }
                case DebugInfo: Int(); Int(); Int(); Byte(); break;
                default: throw new InvalidDataException( $"Unknown code {op:X2} in {Package.PathOf( Export.Index )}." );
            }
            t.To = _Memory;
            return t;
        }

        public static string Short( float f ) => f.ToString( "G6", CultureInfo.InvariantCulture ).ToLowerInvariant();
    }

    /// <summary>Writes compiled code back as UnrealScript, close enough to find it in the source and to show it</summary>
    public sealed class CodeWriter
    {
        // The source may or may not have brackets around an operator, so these two can be left out when looking for it
        public const char Open = '\x01', Close = '\x02';
        private readonly CompiledCode _Code;
        private readonly Func<int, (string Name, uint Flags)> _Native;
        private readonly char _Open, _Close;

        public CodeWriter( CompiledCode code, Func<int, (string, uint)> native, bool marks )
        {
            _Code = code;
            _Native = native;
            _Open = marks ? Open : '(';
            _Close = marks ? Close : ')';
        }

        private string Arguments( CodeToken t ) => string.Join( ", ", t.Kids.Select( Bare ) );

        /// <summary>Without the brackets around the whole thing</summary>
        public string Bare( CodeToken t )
        {
            string s = Write( t );
            if( s.Length < 2 || s[0] != _Open || s[s.Length - 1] != _Close ) return s;
            int depth = 0;
            for( int i = 0; i < s.Length; ++i )
            {
                if( s[i] == _Open ) ++depth;
                if( s[i] == _Close && --depth == 0 && i < s.Length - 1 ) return s;
            }
            return s.Substring( 1, s.Length - 2 );
        }

        public string Write( CodeToken t )
        {
            var p = _Code.Package;
            string Kid( int i ) => Write( t.Kids[i] );
            switch( t.Op )
            {
                case CompiledCode.Local: case CompiledCode.Instance: case CompiledCode.NativeParm: return p.NameOf( t.Value );
                case CompiledCode.Default: return "default." + p.NameOf( t.Value );
                // An explicit cast looks the same as one that the compiler added
                case CompiledCode.BoolVariable: case CompiledCode.Cast: case CompiledCode.EatString: case CompiledCode.Skip: return Kid( 0 );
                case CompiledCode.Context: return $"{Kid( 0 )}.{Kid( 1 )}";
                case CompiledCode.ClassContext: return $"{Kid( 0 )}.{(Kid( 1 ).StartsWith( "default." ) ? "" : "static.")}{Kid( 1 )}";
                case CompiledCode.ArrayElement: case CompiledCode.DynArrayElement: return $"{Kid( 1 )}[{Bare( t.Kids[0] )}]";
                case CompiledCode.DynArrayLength: return Kid( 0 ) + ".Length";
                case CompiledCode.DynArrayInsert: return $"{Kid( 0 )}.Insert({Kid( 1 )}, {Kid( 2 )})";
                case CompiledCode.DynArrayRemove: return $"{Kid( 0 )}.Remove({Kid( 1 )}, {Kid( 2 )})";
                case CompiledCode.StructMember: return $"{Kid( 0 )}.{p.NameOf( t.Value )}";
                case CompiledCode.Let: case CompiledCode.LetBool: case CompiledCode.LetDelegate: return $"{Kid( 0 )} = {Bare( t.Kids[1] )}";
                case CompiledCode.Virtual: return $"{t.Const}({Arguments( t )})";
                case CompiledCode.Global: return $"Global.{t.Const}({Arguments( t )})";
                case CompiledCode.DelegateCall: return $"{t.Const}({Arguments( t )})";
                case CompiledCode.Final:
                {
                    string name = p.NameOf( t.Value ), own = p.PathOf( _Code.Export.Index );
                    bool super = name.Equals( _Code.Export.Name, StringComparison.OrdinalIgnoreCase )
                        && !(t.Value > 0 && p.PathOf( t.Value ).StartsWith( own.Substring( 0, own.LastIndexOf( '.' ) + 1 ), StringComparison.OrdinalIgnoreCase ));
                    return $"{(super ? "Super." : "")}{name}({Arguments( t )})";
                }
                case CompiledCode.Native:
                {
                    var (name, flags) = _Native( t.Value );
                    if( (flags & 0x1000) != 0 && t.Kids.Count == 2 ) return $"{_Open}{Kid( 0 )} {name} {Kid( 1 )}{_Close}";
                    if( (flags & 0x1000) != 0 && t.Kids.Count == 1 ) return (flags & 0x10) != 0 ? name + Kid( 0 ) : Kid( 0 ) + name;
                    return $"{name}({string.Join( ", ", t.Kids.Select( Write ) )})";
                }
                case CompiledCode.StructEqual: return $"{_Open}{Kid( 0 )} == {Kid( 1 )}{_Close}";
                case CompiledCode.StructNotEqual: return $"{_Open}{Kid( 0 )} != {Kid( 1 )}{_Close}";
                case CompiledCode.DynamicCast: return $"{p.NameOf( t.Value )}({Bare( t.Kids[0] )})";
                case CompiledCode.MetaCast: return $"class<{p.NameOf( t.Value )}>({Kid( 0 )})";
                case CompiledCode.Return: return ("return " + Bare( t.Kids[0] )).TrimEnd();
                case CompiledCode.JumpIfNot: return $"if ({Bare( t.Kids[0] )})";
                case CompiledCode.Switch: return $"switch ({Bare( t.Kids[0] )})";
                case CompiledCode.Case: return t.Kids.Count == 0 ? "default:" : $"case {Kid( 0 )}:";
                case CompiledCode.Iterator: return "foreach " + Kid( 0 );
                case CompiledCode.Assert: return $"assert({Bare( t.Kids[0] )})";
                case CompiledCode.GotoLabel: return "goto " + Kid( 0 );
                case CompiledCode.New:
                {
                    string head = string.Join( ", ", t.Kids.Take( 3 ).Select( Write ).Where( s => s.Length > 0 ) );
                    return $"new{(head.Length > 0 ? $"({head})" : "")} {Kid( 3 )}";
                }
                case CompiledCode.IntConst: case CompiledCode.ByteConst: case CompiledCode.IntConstByte: return t.Value.ToString( CultureInfo.InvariantCulture );
                case CompiledCode.FloatConst: { string s = CompiledCode.Short( (float)t.Const ); return s.IndexOfAny( new[] { '.', 'e' } ) >= 0 ? s : s + ".0"; }
                case CompiledCode.StringConst: case CompiledCode.UnicodeConst: return $"\"{t.Const}\"";
                case CompiledCode.NameConst: return $"'{t.Const}'";
                case CompiledCode.RotationConst: case CompiledCode.VectorConst: case CompiledCode.DelegateProperty: return (string)t.Const;
                case CompiledCode.ObjectConst:
                {
                    if( t.Value == 0 ) return "None";
                    string type = p.ClassOf( t.Value );
                    return $"{(type == "Class" ? "class" : type)}'{(t.Value > 0 ? p.Name + "." : "")}{p.PathOf( t.Value )}'";
                }
                case CompiledCode.IntZero: return "0";
                case CompiledCode.IntOne: return "1";
                case CompiledCode.True: return "True";
                case CompiledCode.False: return "False";
                case CompiledCode.NoObject: return "None";
                case CompiledCode.Self: return "self";
                case CompiledCode.Stop: return "stop";
                default: return "";
            }
        }
    }
}
