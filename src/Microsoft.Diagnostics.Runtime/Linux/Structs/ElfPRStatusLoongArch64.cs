// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Runtime.InteropServices;

namespace Microsoft.Diagnostics.Runtime.Utilities
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    internal struct ElfPRStatusLoongArch64 : IElfPRStatus
    {
        public ElfSignalInfo SignalInfo;
        public short CurrentSignal;
        private readonly ushort Padding;
        public ulong SignalsPending;
        public ulong SignalsHeld;

        public uint Pid;
        public uint PPid;
        public uint PGrp;
        public uint Sid;

        public TimeVal64 UserTime;
        public TimeVal64 SystemTime;
        public TimeVal64 CUserTime;
        public TimeVal64 CSystemTime;

        public RegSetLoongArch64 RegisterSet;

        public int FPValid;

        public uint ProcessGroupId => PGrp;

        public uint ThreadId => Pid;

        TimeSpan? IElfPRStatus.UserTime => UserTime.ToTimeSpan();

        TimeSpan? IElfPRStatus.KernelTime => SystemTime.ToTimeSpan();

        public bool CopyRegistersAsContext(uint contextFlags, Span<byte> context) => RegisterSet.CopyContext(contextFlags, context);
    }
}
