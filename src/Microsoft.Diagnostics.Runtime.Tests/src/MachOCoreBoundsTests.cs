// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.IO;
using System.Linq;
using Microsoft.Diagnostics.Runtime.MacOS;
using Xunit;

namespace Microsoft.Diagnostics.Runtime.Tests
{
    public class MachOCoreBoundsTests
    {
        private const uint MachHeader64Magic = 0xfeedfacf;
        private const uint Arm64CpuType = 0x0100000c;
        private const uint MachOCoreFileType = 4;
        private const uint MachODylinkerFileType = 7;
        private const uint Segment64Command = 0x19;

        private const uint ThreadCommand = 4;
        private const uint ArmThreadState64Flavor = 6;
        private const uint ArmThreadState64Size = 68 * 4;
        private const uint ThreadCommandSize = 16 + ArmThreadState64Size;
        private const ulong ThreadInfoAddress = 0x00007ffffff00000;
        private const ulong ThreadInfoLegacyAddress = 0x7fffffff00000000;
        private const int ProcessId = 4321;

        private const uint MachHeaderSize = 32;
        private const uint SegmentCommandSize = 72;
        private const ulong SegmentAddress = 0x1_0000_0000;
        private const ulong SegmentFileOffset = MachHeaderSize + SegmentCommandSize;
        private const ulong SegmentFileSize = 0x1000;
        private const ulong SegmentVmSize = 0x8000;

        [Fact]
        public void DylinkerScanDoesNotReadPastSegmentFileSize()
        {
            using MemoryStream stream = CreateCoreWithDylinkerHeaderPastSegmentFileSize();
            using MachOCoreReader reader = new("test.core", stream, leaveOpen: false);

            Assert.Empty(reader.EnumerateModules());
        }

        [Theory]
        [InlineData(ThreadInfoAddress)]
        [InlineData(ThreadInfoLegacyAddress)]
        public void ThreadsWithTheSameStackPointerKeepTheirIds(ulong threadInfoAddress)
        {
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] threads = { (101, 0x70001000, 1), (102, 0, 2), (103, 0, 3) };
            using MemoryStream stream = CreateCoreWithThreads(threadInfoAddress, threads, threads);
            using MachOCoreReader reader = new("test.core", stream, leaveOpen: false);

            Assert.Equal(new uint[] { 101, 102, 103 }, reader.EnumerateOSThreadIds().OrderBy(id => id));
            foreach ((uint id, ulong stackPointer, ulong programCounter) in threads)
                Assert.Equal((stackPointer, programCounter), ReadStackPointerAndProgramCounter(reader, id));
        }

        [Fact]
        public void ThreadsInAnotherOrderAreFoundByStackPointer()
        {
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] threads = { (101, 0x70001000, 1), (102, 0x70002000, 2) };
            using MemoryStream stream = CreateCoreWithThreads(ThreadInfoAddress, threads, threads.Reverse().ToArray());
            using MachOCoreReader reader = new("test.core", stream, leaveOpen: false);

            foreach ((uint id, ulong stackPointer, ulong programCounter) in threads)
                Assert.Equal((stackPointer, programCounter), ReadStackPointerAndProgramCounter(reader, id));
        }

        [Fact]
        public void ThreadNamedTwiceDoesNotFailTheDump()
        {
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] threads = { (101, 0x70001000, 1), (101, 0x70001000, 2) };
            using MemoryStream stream = CreateCoreWithThreads(ThreadInfoAddress, threads, threads);
            using MachOCoreReader reader = new("test.core", stream, leaveOpen: false);

            Assert.Equal(101u, Assert.Single(reader.EnumerateOSThreadIds()));
            Assert.Equal((0x70001000ul, 1ul), ReadStackPointerAndProgramCounter(reader, 101));
        }

        [Fact]
        public void OnlyTheLastThreadInfoIsUsed()
        {
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] threads = { (101, 0x70001000, 1), (102, 0, 2), (103, 0, 3) };
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] others = { (1, 0x70001000, 1), (2, 0, 2), (3, 0, 3) };
            using MemoryStream stream = CreateCoreWithThreads(ThreadInfoAddress, threads, others, others, threads);
            using MachOCoreReader reader = new("test.core", stream, leaveOpen: false);

            Assert.Equal(new uint[] { 101, 102, 103 }, reader.EnumerateOSThreadIds().OrderBy(id => id));
        }

        [Fact]
        public void ProcessIdIsReadFromTheThreadInfo()
        {
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] threads = { (101, 0x70001000, 1) };
            using MemoryStream stream = CreateCoreWithThreads(ThreadInfoAddress, threads, threads);
            using MachOCoreReader reader = new("test.core", stream, leaveOpen: false);

            Assert.Equal(ProcessId, reader.ProcessId);
        }

        // createdump of .NET 10 and 11 leaves 8 bytes behind the thread states of arm64 that can hold anything
        [Theory]
        [InlineData(0ul)]
        [InlineData(0xe3b1b1619219_00ceul)]
        [InlineData(0xffffffff_00000006ul)]
        public void BytesBehindTheThreadStatesAreIgnored(ulong trailing)
        {
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] threads = { (101, 0x70001000, 1), (102, 0x70002000, 2) };
            using MemoryStream stream = CreateCoreWithThreads(ThreadInfoAddress, threads, trailing, threads);
            using MachOCoreReader reader = new("test.core", stream, leaveOpen: false);

            foreach ((uint id, ulong stackPointer, ulong programCounter) in threads)
                Assert.Equal((stackPointer, programCounter), ReadStackPointerAndProgramCounter(reader, id));
        }

        [Fact]
        public void ThreadStateThatDoesNotFitFailsTheDump()
        {
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] threads = { (101, 0x70001000, 1) };
            using MemoryStream stream = CreateCoreWithThreads(ThreadInfoAddress, threads, threads);
            stream.Position = MachHeaderSize + SegmentCommandSize + 12;
            stream.Write(System.BitConverter.GetBytes(ArmThreadState64Size), 0, 4);
            stream.Position = 0;

            Assert.Throws<InvalidDataException>(() => new MachOCoreReader("test.core", stream, leaveOpen: false));
        }

        private static (ulong StackPointer, ulong ProgramCounter) ReadStackPointerAndProgramCounter(MachOCoreReader reader, uint threadId)
        {
            // CONTEXT of winnt.h for ARM64
            const uint ContextControl = 0x00400001;
            byte[] context = new byte[0x390];
            Assert.True(reader.GetThreadContext(threadId, ContextControl, context));
            return (System.BitConverter.ToUInt64(context, 0x100), System.BitConverter.ToUInt64(context, 0x108));
        }

        private static MemoryStream CreateCoreWithThreads(
            ulong threadInfoAddress,
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] threads,
            params (uint Id, ulong StackPointer, ulong ProgramCounter)[][] threadInfos)
            => CreateCoreWithThreads(threadInfoAddress, threads, null, threadInfos);

        private static MemoryStream CreateCoreWithThreads(
            ulong threadInfoAddress,
            (uint Id, ulong StackPointer, ulong ProgramCounter)[] threads,
            ulong? trailing,
            params (uint Id, ulong StackPointer, ulong ProgramCounter)[][] threadInfos)
        {
            uint threadCommandSize = ThreadCommandSize + (trailing.HasValue ? 8u : 0);
            MemoryStream stream = new();
            using BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true);

            uint commandBytes = checked((uint)threadInfos.Length * SegmentCommandSize + (uint)threads.Length * threadCommandSize);
            WriteMachHeader(writer, MachOCoreFileType, checked((uint)threads.Length + (uint)threadInfos.Length), commandBytes);

            ulong threadInfoOffset = MachHeaderSize + commandBytes;
            foreach ((uint, ulong, ulong)[] entries in threadInfos)
            {
                ulong threadInfoSize = 24 + 16 * (ulong)entries.Length;
                writer.Write(Segment64Command);
                writer.Write(SegmentCommandSize);
                writer.Write(new byte[16]);
                writer.Write(threadInfoAddress);
                writer.Write(threadInfoSize);
                writer.Write(threadInfoOffset);
                writer.Write(threadInfoSize);
                writer.Write(new byte[16]);
                threadInfoOffset += threadInfoSize;
            }

            foreach ((_, ulong stackPointer, ulong programCounter) in threads)
            {
                writer.Write(ThreadCommand);
                writer.Write(threadCommandSize);
                writer.Write(ArmThreadState64Flavor);
                writer.Write(ArmThreadState64Size / 4);
                writer.Write(new byte[31 * 8]); // x0-x28, fp, lr
                writer.Write(stackPointer);
                writer.Write(programCounter);
                writer.Write(new byte[8]); // cpsr, flags
                if (trailing.HasValue)
                    writer.Write(trailing.Value);
            }

            byte[] signature = new byte[16];
            System.Text.Encoding.ASCII.GetBytes("THREADINFO").CopyTo(signature, 0);
            foreach ((uint, ulong, ulong)[] entries in threadInfos)
            {
                writer.Write(signature);
                writer.Write((uint)ProcessId);
                writer.Write((uint)entries.Length);
                foreach ((uint id, ulong stackPointer, _) in entries)
                {
                    writer.Write(id);
                    writer.Write(0u);
                    writer.Write(stackPointer);
                }
            }

            stream.Position = 0;
            return stream;
        }

        private static MemoryStream CreateCoreWithDylinkerHeaderPastSegmentFileSize()
        {
            MemoryStream stream = new();
            using BinaryWriter writer = new(stream, System.Text.Encoding.UTF8, leaveOpen: true);

            WriteMachHeader(
                writer,
                fileType: MachOCoreFileType,
                commandCount: 1,
                commandBytes: SegmentCommandSize);

            writer.Write(Segment64Command);
            writer.Write(SegmentCommandSize);
            writer.Write(new byte[16]);
            writer.Write(SegmentAddress);
            writer.Write(SegmentVmSize);
            writer.Write(SegmentFileOffset);
            writer.Write(SegmentFileSize);
            writer.Write(0u);
            writer.Write(0u);
            writer.Write(0u);
            writer.Write(0u);

            writer.Write(new byte[checked((int)SegmentFileSize)]);

            WriteMachHeader(
                writer,
                fileType: MachODylinkerFileType,
                commandCount: uint.MaxValue,
                commandBytes: 0);

            stream.Position = 0;
            return stream;
        }

        private static void WriteMachHeader(
            BinaryWriter writer,
            uint fileType,
            uint commandCount,
            uint commandBytes)
        {
            writer.Write(MachHeader64Magic);
            writer.Write(Arm64CpuType);
            writer.Write(0u);
            writer.Write(fileType);
            writer.Write(commandCount);
            writer.Write(commandBytes);
            writer.Write(0u);
            writer.Write(0u);
        }
    }
}
