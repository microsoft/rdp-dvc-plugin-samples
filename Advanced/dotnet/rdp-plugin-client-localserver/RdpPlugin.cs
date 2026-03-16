// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using Rdp.Plugin.Client.Common;
using Windows.Win32.System.RemoteDesktop;

namespace Rdp.Plugin.Client.LocalServer
{
    /// <summary>
    /// RDP Dynamic Virtual Channel plugin implementation for LocalServer hosting.
    /// Implements the IWTSPlugin interface to handle DVC channel creation and communication.
    /// </summary>
    /// <remarks>
    /// IMPORTANT: DVC plugins require MTA/free-threading; methods may be called from any thread.
    /// This class is registered as a COM object and activated by the RDP client.
    /// </remarks>
    [ComVisible(true)]
    [Guid("D8B80669-C06A-4BD1-9CB1-3B7168C9E3A3")]
    [ComDefaultInterface(typeof(IWTSPlugin))]
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)]
    public sealed class RdpPlugin : RdpPluginBase
    {
        #region Static Properties

        /// <summary>
        /// COM CLSID for the DVC plugin, extracted from the class's GuidAttribute.
        /// Used for COM registration and activation.
        /// </summary>
        public static Guid PluginClsid => typeof(RdpPlugin).GUID;

        #endregion

        #region Overrides

        /// <summary>
        /// Log prefix identifier for console output.
        /// </summary>
        protected override string LogPrefix => "[DvcPlugin]";

        #endregion

        #region Constructor

        /// <summary>
        /// Initializes a new instance of the RdpPlugin class.
        /// Called by COM runtime during activation.
        /// </summary>
        public RdpPlugin() : base(log: Console.WriteLine)
        {
        }

        #endregion
    }
}
