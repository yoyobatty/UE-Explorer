using System;
using System.Collections.Generic;
using System.Xml.Serialization;
using UELib;

namespace UEExplorer
{
    [System.Reflection.ObfuscationAttribute(Exclude = true)]
    public class XMLSettings
    {																									  
        #region Unreal Packages Decompiler Related Members
        public string NTLPath = "NativesTableList_UDK-2012-05";

        public UnrealPackage.InitFlags InitFlags = UnrealPackage.InitFlags.All;
        public bool bForceVersion;
        public bool bForceLicenseeMode;
        public ushort Version;
        public ushort LicenseeMode;
        public string Platform = "Auto";
        #endregion

        #region Unreal Cache Extractor Related Membbers
        public string InitialCachePath = String.Empty;
        #endregion

        #region DECOMPILER
        public bool bSuppressComments;
        public bool bShowDecompilerNotes;
        /// Shows a class the way it was written, if the package still has its source.
        public bool bShowOriginalSource = true;
        public string PreBeginBracket = "%NEWLINE%%TABS%";
        public string PreEndBracket = "%NEWLINE%%TABS%";
        public int Indention = 4;
        public List<string> VariableTypes;
        #endregion

        #region UI
        /// Follows the setting of Windows if it's not set.
        public bool? DarkMode;
        #endregion

        #region THIRDPARY
        public string UEModelAppPath = String.Empty;
        public string HEXWorkshopAppPath = String.Empty;
        public string ImHexAppPath = String.Empty;
        #endregion

        [XmlRoot("State")]
        public class State
        {
            [XmlElement("Id")]
            public string Id;

            [XmlElement("SearchObjectValue")]
            public string SearchObjectValue;

            public State()
            {
                
            }

            public State( string id )
            {
                Id = id;
            }

            public void Update()
            {
                Program.SaveConfig();
            }
        }

        [XmlArray("States")]
        public List<State> States;

        public State GetState( string id )
        {
            if( States == null )
            {
                States = new List<State>();    
            }

            var index = States.FindIndex( s => s.Id == id );
            if( index != -1 )
            {
                return States[index];
            }

            var state = new State( id );
            States.Add( state );
            Program.SaveConfig();
            return state;
        }
    }
}
