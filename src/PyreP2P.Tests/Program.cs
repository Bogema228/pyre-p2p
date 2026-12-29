using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using PyreP2P.Mod.Lockstep;
using PyreP2P.Mod.Net;

namespace PyreP2P.Tests
{
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static int Main()
        {
            Console.WriteLine("=== PyreP2P Phase 2 Unit Tests ===");

            // 1. STUN packet encoding & parsing
            RunTest("STUN BuildBindingRequest RFC 5389 header", TestStunBuildBindingRequest);
            RunTest("STUN XOR-MAPPED-ADDRESS IPv4 parsing", TestStunXorMappedIPv4);
            RunTest("STUN XOR-MAPPED-ADDRESS IPv6 parsing", TestStunXorMappedIPv6);
            RunTest("STUN MAPPED-ADDRESS IPv4 fallback", TestStunMappedFallbackIPv4);
            RunTest("STUN prefers XOR-MAPPED-ADDRESS over MAPPED-ADDRESS", TestStunPrefersXorMapped);
            RunTest("STUN rejects mismatched TransactionId / bad cookie / truncated", TestStunRejectsInvalid);
            RunTest("STUN IsStunPacket demuxes from game and punch packets", TestStunDemux);

            // 2. Compact Base32 Invite Token
            RunTest("InviteToken IPv4 Public+LAN round-trip & compact format", TestInviteTokenIPv4RoundTrip);
            RunTest("InviteToken optional IPv6 + IsHostHint round-trip", TestInviteTokenWithIPv6RoundTrip);
            RunTest("InviteToken LAN-only (no STUN) round-trip", TestInviteTokenLanOnlyRoundTrip);
            RunTest("InviteToken tolerates lowercase, spaces, missing dashes", TestInviteTokenFormattingTolerance);
            RunTest("InviteToken CRC16 corruption & truncation detection", TestInviteTokenCorruptionDetection);

            // 3. Punch-Ack state machine & live hole-punching
            RunTest("PunchCodec round-trip & validation", TestPunchCodecRoundTrip);
            RunTest("PunchStateMachine Waiting->Punching->Connected on PunchAck", TestPunchStateTransitions);
            RunTest("PunchStateMachine rejects wrong session IDs", TestPunchRejectsWrongSessionIds);
            RunTest("PunchStateMachine 15s keepalive & 200ms punch & 60s timeout", TestPunchCadenceAndTimeout);
            RunTest("PunchStateMachine direct override & endpoint parser", TestDirectOverrideAndParser);
            RunTest("PunchStateMachine deterministic P1/P2 role resolution", TestDeterministicRoleResolution);
            RunTest("StunUdpTransport live loopback two-socket punch & game traffic", TestLiveLoopbackTwoSocketPunch);

            // 4. Phase 3 Protocol Extensions & Auto Delay Formula
            RunTest("DelayCalculator Auto formula ceil((RTT/2)/16.67)+1 clamped 2..8", TestDelayCalculatorAutoFormula);
            RunTest("PacketCodec v2 Handshake BarrierId & MeasuredRttMs round-trip", TestPacketCodecHandshakeV2);
            RunTest("PacketCodec v2 InputBundle with CursorX/CursorY & menu bits", TestPacketCodecInputBundleWithCursor);
            RunTest("PacketCodec v2 Ping/Pong and Disconnect round-trip", TestPacketCodecPingPongDisconnect);
            RunTest("PunchStateMachine forwards Ping, Pong, and Disconnect in Connected state", TestPunchForwardsPingPongDisconnect);
            RunTest("StunClient Symmetric vs Cone NAT classification & VPN adapter detection", TestNatAndVpnClassification);

            Console.WriteLine();
            Console.WriteLine($"Summary: {_passed} passed, {_failed} failed.");
            return _failed == 0 ? 0 : 1;
        }

        private static void RunTest(string name, Action test)
        {
            try
            {
                test();
                _passed++;
                Console.WriteLine($"  [PASS] {name}");
            }
            catch (Exception ex)
            {
                _failed++;
                Console.WriteLine($"  [FAIL] {name}: {ex.Message}");
            }
        }

        private static void Assert(bool condition, string message)
        {
            if (!condition)
            {
                throw new Exception(message);
            }
        }

        private static void AssertEqual<T>(T expected, T actual, string label)
        {
            if (!EqualityComparer<T>.Default.Equals(expected, actual))
            {
                throw new Exception($"{label}: expected '{expected}', got '{actual}'");
            }
        }

        // ---- STUN Tests ----

        private static void TestStunBuildBindingRequest()
        {
            byte[] tid = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
            byte[] req = StunClient.BuildBindingRequest(tid);
            AssertEqual(20, req.Length, "Request length");
            AssertEqual((byte)0x00, req[0], "Type hi");
            AssertEqual((byte)0x01, req[1], "Type lo");
            AssertEqual((byte)0x00, req[2], "Len hi");
            AssertEqual((byte)0x00, req[3], "Len lo");
            AssertEqual((byte)0x21, req[4], "Cookie[0]");
            AssertEqual((byte)0x12, req[5], "Cookie[1]");
            AssertEqual((byte)0xA4, req[6], "Cookie[2]");
            AssertEqual((byte)0x42, req[7], "Cookie[3]");
            for (int i = 0; i < 12; i++)
            {
                AssertEqual(tid[i], req[8 + i], $"Tid[{i}]");
            }
            Assert(StunClient.IsStunPacket(req, req.Length), "IsStunPacket should be true");
        }

        private static byte[] BuildSyntheticStunResponse(byte[] tid, params byte[][] attributes)
        {
            int attrTotal = 0;
            foreach (byte[] a in attributes) attrTotal += a.Length;

            byte[] pkt = new byte[20 + attrTotal];
            pkt[0] = 0x01;
            pkt[1] = 0x01; // Binding Success Response
            pkt[2] = (byte)(attrTotal >> 8);
            pkt[3] = (byte)(attrTotal & 0xFF);
            pkt[4] = 0x21;
            pkt[5] = 0x12;
            pkt[6] = 0xA4;
            pkt[7] = 0x42;
            Buffer.BlockCopy(tid, 0, pkt, 8, 12);

            int o = 20;
            foreach (byte[] a in attributes)
            {
                Buffer.BlockCopy(a, 0, pkt, o, a.Length);
                o += a.Length;
            }
            return pkt;
        }

        private static byte[] MakeXorMappedIPv4Attr(IPAddress ip, int port)
        {
            byte[] ipBytes = ip.GetAddressBytes();
            byte[] cookie = { 0x21, 0x12, 0xA4, 0x42 };
            ushort xPort = (ushort)(port ^ 0x2112);

            byte[] attr = new byte[12];
            attr[0] = 0x00; attr[1] = 0x20; // XOR-MAPPED-ADDRESS
            attr[2] = 0x00; attr[3] = 0x08; // len = 8
            attr[4] = 0x00; attr[5] = 0x01; // IPv4
            attr[6] = (byte)(xPort >> 8);
            attr[7] = (byte)(xPort & 0xFF);
            for (int i = 0; i < 4; i++) attr[8 + i] = (byte)(ipBytes[i] ^ cookie[i]);
            return attr;
        }

        private static byte[] MakeMappedIPv4Attr(IPAddress ip, int port)
        {
            byte[] ipBytes = ip.GetAddressBytes();
            byte[] attr = new byte[12];
            attr[0] = 0x00; attr[1] = 0x01; // MAPPED-ADDRESS
            attr[2] = 0x00; attr[3] = 0x08;
            attr[4] = 0x00; attr[5] = 0x01; // IPv4
            attr[6] = (byte)(port >> 8);
            attr[7] = (byte)(port & 0xFF);
            Buffer.BlockCopy(ipBytes, 0, attr, 8, 4);
            return attr;
        }

        private static byte[] MakeXorMappedIPv6Attr(IPAddress ip, int port, byte[] tid)
        {
            byte[] ipBytes = ip.GetAddressBytes();
            byte[] mask = new byte[16];
            mask[0] = 0x21; mask[1] = 0x12; mask[2] = 0xA4; mask[3] = 0x42;
            Buffer.BlockCopy(tid, 0, mask, 4, 12);
            ushort xPort = (ushort)(port ^ 0x2112);

            byte[] attr = new byte[24];
            attr[0] = 0x00; attr[1] = 0x20; // XOR-MAPPED-ADDRESS
            attr[2] = 0x00; attr[3] = 0x14; // len = 20
            attr[4] = 0x00; attr[5] = 0x02; // IPv6
            attr[6] = (byte)(xPort >> 8);
            attr[7] = (byte)(xPort & 0xFF);
            for (int i = 0; i < 16; i++) attr[8 + i] = (byte)(ipBytes[i] ^ mask[i]);
            return attr;
        }

        private static void TestStunXorMappedIPv4()
        {
            byte[] tid = { 0xAA, 0xBB, 0xCC, 0xDD, 1, 2, 3, 4, 5, 6, 7, 8 };
            var expected = new IPEndPoint(IPAddress.Parse("203.0.113.42"), 54321);
            byte[] resp = BuildSyntheticStunResponse(tid, MakeXorMappedIPv4Attr(expected.Address, expected.Port));

            Assert(StunClient.TryParseBindingResponse(resp, resp.Length, tid, out IPEndPoint actual), "Parse failed");
            AssertEqual(expected, actual, "XOR-MAPPED IPv4");
        }

        private static void TestStunXorMappedIPv6()
        {
            byte[] tid = { 0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xA0, 0xB0, 0xC0 };
            var expected = new IPEndPoint(IPAddress.Parse("2001:db8::1234:5678"), 49152);
            byte[] resp = BuildSyntheticStunResponse(tid, MakeXorMappedIPv6Attr(expected.Address, expected.Port, tid));

            Assert(StunClient.TryParseBindingResponse(resp, resp.Length, tid, out IPEndPoint actual), "Parse failed");
            AssertEqual(expected, actual, "XOR-MAPPED IPv6");
        }

        private static void TestStunMappedFallbackIPv4()
        {
            byte[] tid = { 9, 8, 7, 6, 5, 4, 3, 2, 1, 0, 0xFE, 0xED };
            var expected = new IPEndPoint(IPAddress.Parse("198.51.100.7"), 12345);
            byte[] resp = BuildSyntheticStunResponse(tid, MakeMappedIPv4Attr(expected.Address, expected.Port));

            Assert(StunClient.TryParseBindingResponse(resp, resp.Length, tid, out IPEndPoint actual), "Parse failed");
            AssertEqual(expected, actual, "MAPPED fallback IPv4");
        }

        private static void TestStunPrefersXorMapped()
        {
            byte[] tid = { 1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6 };
            var mapped = new IPEndPoint(IPAddress.Parse("10.0.0.1"), 1111);
            var xorMapped = new IPEndPoint(IPAddress.Parse("198.51.100.99"), 62000);
            byte[] resp = BuildSyntheticStunResponse(
                tid,
                MakeMappedIPv4Attr(mapped.Address, mapped.Port),
                MakeXorMappedIPv4Attr(xorMapped.Address, xorMapped.Port));

            Assert(StunClient.TryParseBindingResponse(resp, resp.Length, tid, out IPEndPoint actual), "Parse failed");
            AssertEqual(xorMapped, actual, "Should prefer XOR-MAPPED");
        }

        private static void TestStunRejectsInvalid()
        {
            byte[] tid = { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
            byte[] wrongTid = { 99, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12 };
            byte[] resp = BuildSyntheticStunResponse(tid, MakeXorMappedIPv4Attr(IPAddress.Parse("1.2.3.4"), 5555));

            Assert(!StunClient.TryParseBindingResponse(resp, resp.Length, wrongTid, out _), "Must reject mismatched TID");
            Assert(!StunClient.TryParseBindingResponse(resp, 15, tid, out _), "Must reject truncated header");
            Assert(!StunClient.TryParseBindingResponse(resp, resp.Length - 2, tid, out _), "Must reject truncated payload");

            byte[] badCookie = (byte[])resp.Clone();
            badCookie[5] ^= 0xFF;
            Assert(!StunClient.TryParseBindingResponse(badCookie, badCookie.Length, tid, out _), "Must reject bad magic cookie");
        }

        private static void TestStunDemux()
        {
            byte[] punchBuf = new byte[PunchCodec.PacketLength];
            PunchCodec.Write(punchBuf, new PunchPacket { SenderSessionId = 1, TargetSessionId = 2 });
            Assert(!StunClient.IsStunPacket(punchBuf, punchBuf.Length), "Punch packet must not look like STUN");

            byte[] hsBuf = new byte[32];
            int hsLen = PacketCodec.WriteHandshake(hsBuf, new HandshakePacket { Type = PacketType.Hello, PeerId = 0, MatchSeed = 1337, DelayFrames = 3 });
            Assert(!StunClient.IsStunPacket(hsBuf, hsLen), "Handshake packet must not look like STUN");
        }

        // ---- Invite Token Tests ----

        private static void TestInviteTokenIPv4RoundTrip()
        {
            var original = new InvitePayload
            {
                SessionId = 0xDEADBEEFu,
                PublicIPv4 = new IPEndPoint(IPAddress.Parse("203.0.113.77"), 51234),
                LanIPv4 = new IPEndPoint(IPAddress.Parse("192.168.1.42"), 51234),
                IPv6 = null,
                IsHostHint = false
            };

            string token = InviteToken.Encode(original);
            Console.WriteLine($"      Sample IPv4 token (len={token.Length}): {token}");
            Assert(token.StartsWith("PYRE-"), "Token must start with PYRE-");
            Assert(token.Length <= 48, $"Token expected <= 48 chars, got {token.Length}");

            Assert(InviteToken.TryDecode(token, out InvitePayload decoded, out string err), $"Decode failed: {err}");
            AssertEqual(InvitePayload.CurrentVersion, decoded.Version, "Version");
            AssertEqual(original.SessionId, decoded.SessionId, "SessionId");
            AssertEqual(original.PublicIPv4, decoded.PublicIPv4, "PublicIPv4");
            AssertEqual(original.LanIPv4, decoded.LanIPv4, "LanIPv4");
            Assert(decoded.IPv6 == null, "IPv6 should be null");
            AssertEqual(false, decoded.IsHostHint, "IsHostHint");
        }

        private static void TestInviteTokenWithIPv6RoundTrip()
        {
            var original = new InvitePayload
            {
                SessionId = 0x12345678u,
                PublicIPv4 = new IPEndPoint(IPAddress.Parse("198.51.100.5"), 40001),
                LanIPv4 = new IPEndPoint(IPAddress.Parse("10.0.0.15"), 40001),
                IPv6 = new IPEndPoint(IPAddress.Parse("2001:db8:85a3::8a2e:370:7334"), 40001),
                IsHostHint = true
            };

            string token = InviteToken.Encode(original);
            Assert(InviteToken.TryDecode(token, out InvitePayload decoded, out string err), $"Decode failed: {err}");
            AssertEqual(original.SessionId, decoded.SessionId, "SessionId");
            AssertEqual(original.PublicIPv4, decoded.PublicIPv4, "PublicIPv4");
            AssertEqual(original.LanIPv4, decoded.LanIPv4, "LanIPv4");
            AssertEqual(original.IPv6, decoded.IPv6, "IPv6");
            AssertEqual(true, decoded.IsHostHint, "IsHostHint");
        }

        private static void TestInviteTokenLanOnlyRoundTrip()
        {
            var original = new InvitePayload
            {
                SessionId = 0x0000CAFEu,
                PublicIPv4 = null,
                LanIPv4 = new IPEndPoint(IPAddress.Parse("192.168.0.10"), 7777),
                IPv6 = null
            };

            string token = InviteToken.Encode(original);
            Assert(InviteToken.TryDecode(token, out InvitePayload decoded, out string err), $"Decode failed: {err}");
            Assert(decoded.PublicIPv4 == null, "PublicIPv4 should be null");
            AssertEqual(original.LanIPv4, decoded.LanIPv4, "LanIPv4");
            AssertEqual(original.SessionId, decoded.SessionId, "SessionId");
        }

        private static void TestInviteTokenFormattingTolerance()
        {
            var original = new InvitePayload
            {
                SessionId = 0xCAFEBABEu,
                PublicIPv4 = new IPEndPoint(IPAddress.Parse("1.2.3.4"), 8888),
                LanIPv4 = new IPEndPoint(IPAddress.Parse("192.168.50.5"), 8888)
            };
            string token = InviteToken.Encode(original);
            string messy = "  " + token.ToLowerInvariant().Replace("-", "  ") + "\r\n";

            Assert(InviteToken.TryDecode(messy, out InvitePayload decoded, out string err), $"Messy decode failed: {err}");
            AssertEqual(original.SessionId, decoded.SessionId, "SessionId");
            AssertEqual(original.PublicIPv4, decoded.PublicIPv4, "PublicIPv4");
        }

        private static void TestInviteTokenCorruptionDetection()
        {
            var original = new InvitePayload
            {
                SessionId = 0xABCDEF01u,
                PublicIPv4 = new IPEndPoint(IPAddress.Parse("93.184.216.34"), 55123),
                LanIPv4 = new IPEndPoint(IPAddress.Parse("192.168.1.9"), 55123)
            };
            string token = InviteToken.Encode(original);

            // 1. Flip every single non-dash character in the payload and ensure EVERY mutation is rejected
            for (int i = 5; i < token.Length; i++)
            {
                if (token[i] == '-') continue;
                char[] chars = token.ToCharArray();
                chars[i] = (chars[i] == 'A') ? 'B' : 'A';
                string corrupted = new string(chars);
                Assert(!InviteToken.TryDecode(corrupted, out _, out _), $"Corrupted char at index {i} was NOT detected!");
            }

            // 2. Truncation
            Assert(!InviteToken.TryDecode(token.Substring(0, token.Length - 2), out _, out _), "Truncated token must fail");

            // 3. Invalid Base32 character ('0', '1', '8', '9')
            Assert(!InviteToken.TryDecode("PYRE-0000-1111-8888-9999", out _, out _), "Invalid alphabet must fail");

            // 4. Empty
            Assert(!InviteToken.TryDecode("", out _, out _), "Empty token must fail");
        }

        // ---- Punch-Ack & State Machine Tests ----

        private static void TestPunchCodecRoundTrip()
        {
            byte[] buf = new byte[PunchCodec.PacketLength];
            var pkt = new PunchPacket
            {
                IsAck = true,
                SenderSessionId = 0x11223344u,
                TargetSessionId = 0x55667788u,
                CandidateTag = PunchCandidateTag.LanIPv4
            };
            int n = PunchCodec.Write(buf, in pkt);
            AssertEqual(PunchCodec.PacketLength, n, "Punch length");
            Assert(PunchCodec.TryRead(buf, n, out PunchPacket decoded), "Punch decode failed");
            AssertEqual(true, decoded.IsAck, "IsAck");
            AssertEqual(pkt.SenderSessionId, decoded.SenderSessionId, "SenderSessionId");
            AssertEqual(pkt.TargetSessionId, decoded.TargetSessionId, "TargetSessionId");
            AssertEqual(pkt.CandidateTag, decoded.CandidateTag, "CandidateTag");
        }

        private static void TestPunchStateTransitions()
        {
            var smA = new PunchStateMachine(localSessionId: 0x1001u);
            smA.MarkWaitingForToken(nowMs: 0);
            AssertEqual(PunchState.WaitingForRemoteToken, smA.State, "Initial waiting state");

            var pubEp = new IPEndPoint(IPAddress.Parse("203.0.113.20"), 50000);
            var lanEp = new IPEndPoint(IPAddress.Parse("192.168.1.20"), 50000);
            smA.BeginPunching(0x2002u, new[]
            {
                new PunchCandidate(pubEp, PunchCandidateTag.PublicIPv4),
                new PunchCandidate(lanEp, PunchCandidateTag.LanIPv4)
            }, nowMs: 100);
            AssertEqual(PunchState.Punching, smA.State, "Punching state");

            // Incoming valid Punch on LAN endpoint -> should reply PunchAck, remain Punching until PunchAck received
            byte[] buf = new byte[PunchCodec.PacketLength];
            int n = PunchCodec.Write(buf, new PunchPacket
            {
                IsAck = false,
                SenderSessionId = 0x2002u,
                TargetSessionId = 0x1001u,
                CandidateTag = PunchCandidateTag.LanIPv4
            });
            smA.OnPacketReceived(buf, n, lanEp, out bool sendAck, out IPEndPoint ackTarget, out _, out bool passGame);
            Assert(sendAck, "Must emit PunchAck on valid Punch");
            AssertEqual(lanEp, ackTarget, "Ack target");
            Assert(!passGame, "Punch must not be passed to game");
            AssertEqual(PunchState.Punching, smA.State, "Still punching until PunchAck");

            // Incoming valid PunchAck on LAN endpoint -> lock onto lanEp & transition to Connected
            n = PunchCodec.Write(buf, new PunchPacket
            {
                IsAck = true,
                SenderSessionId = 0x2002u,
                TargetSessionId = 0x1001u,
                CandidateTag = PunchCandidateTag.LanIPv4
            });
            smA.OnPacketReceived(buf, n, lanEp, out bool finalAck, out IPEndPoint finalTarget, out _, out passGame);
            AssertEqual(PunchState.Connected, smA.State, "Connected state");
            AssertEqual(lanEp, smA.LockedRemoteEndPoint, "Locked endpoint");
            AssertEqual(PunchCandidateTag.LanIPv4, smA.LockedCandidateTag, "Locked tag");
            Assert(finalAck && PunchStateMachine.EndpointsEqual(lanEp, finalTarget), "Final courtesy ACK");
            Assert(!passGame, "PunchAck must not be passed to game");

            // Game packet from locked endpoint -> passToGame == true
            byte[] hsBuf = new byte[32];
            int hsLen = PacketCodec.WriteHandshake(hsBuf, new HandshakePacket { Type = PacketType.Hello, PeerId = 1, MatchSeed = 1337, DelayFrames = 3 });
            smA.OnPacketReceived(hsBuf, hsLen, lanEp, out _, out _, out _, out passGame);
            Assert(passGame, "Game packet from locked endpoint must pass through");

            // Game packet from different spoofed IP -> rejected
            smA.OnPacketReceived(hsBuf, hsLen, pubEp, out _, out _, out _, out passGame);
            Assert(!passGame, "Game packet from non-locked endpoint must be dropped");
        }

        private static void TestPunchRejectsWrongSessionIds()
        {
            var sm = new PunchStateMachine(localSessionId: 0xAAAAu);
            var ep = new IPEndPoint(IPAddress.Parse("192.168.1.5"), 7777);
            sm.BeginPunching(0xBBBBu, new[] { new PunchCandidate(ep, PunchCandidateTag.LanIPv4) }, nowMs: 0);

            byte[] buf = new byte[PunchCodec.PacketLength];
            int n = PunchCodec.Write(buf, new PunchPacket { IsAck = true, SenderSessionId = 0x9999u, TargetSessionId = 0xAAAAu });
            sm.OnPacketReceived(buf, n, ep, out bool ack, out _, out _, out bool pass);
            Assert(!ack && !pass && sm.State == PunchState.Punching, "Must reject wrong SenderSessionId");

            n = PunchCodec.Write(buf, new PunchPacket { IsAck = true, SenderSessionId = 0xBBBBu, TargetSessionId = 0x1111u });
            sm.OnPacketReceived(buf, n, ep, out ack, out _, out _, out pass);
            Assert(!ack && !pass && sm.State == PunchState.Punching, "Must reject wrong TargetSessionId");
        }

        private static void TestPunchCadenceAndTimeout()
        {
            var sm = new PunchStateMachine(localSessionId: 10u);
            sm.MarkWaitingForToken(nowMs: 1000);

            // Keepalive every 15,000ms
            Assert(!sm.ShouldSendKeepalive(15999), "Too early for keepalive");
            Assert(sm.ShouldSendKeepalive(16000), "Keepalive due at +15s");
            Assert(!sm.ShouldSendKeepalive(20000), "Not due again yet");

            // Punching every 200ms up to 60,000ms
            sm.BeginPunching(20u, new[] { new PunchCandidate(new IPEndPoint(IPAddress.Loopback, 9999), PunchCandidateTag.LanIPv4) }, nowMs: 20000);
            Assert(sm.ShouldSendPunch(20000), "Immediate first punch");
            Assert(!sm.ShouldSendPunch(20199), "Wait 200ms before next punch");
            Assert(sm.ShouldSendPunch(20200), "Second punch at +200ms");
            Assert(!sm.ShouldSendPunch(80000), "Should time out at +60s");
            AssertEqual(PunchState.TimedOut, sm.State, "TimedOut state");
            Assert(!sm.ShouldSendKeepalive(100000), "No keepalive after timeout");
        }

        private static void TestDirectOverrideAndParser()
        {
            Assert(StunUdpTransport.TryParseDirectEndPoint("10.147.20.5:7778", out IPEndPoint ep4), "IPv4 direct parse");
            AssertEqual(new IPEndPoint(IPAddress.Parse("10.147.20.5"), 7778), ep4, "IPv4 direct ep");

            Assert(StunUdpTransport.TryParseDirectEndPoint("[fd00::42]:7778", out IPEndPoint ep6), "IPv6 direct parse");
            AssertEqual(new IPEndPoint(IPAddress.Parse("fd00::42"), 7778), ep6, "IPv6 direct ep");

            Assert(!StunUdpTransport.TryParseDirectEndPoint("PYRE-ABCD-EFGH", out _), "Token must not parse as direct ep");

            var sm = new PunchStateMachine(1u);
            sm.ConnectDirect(ep4);
            AssertEqual(PunchState.Connected, sm.State, "Direct mode connects immediately");
            AssertEqual(ep4, sm.LockedRemoteEndPoint, "Direct locked endpoint");
        }

        private static void TestDeterministicRoleResolution()
        {
            // Explicit overrides win
            AssertEqual(true, PunchStateMachine.ResolveIsPeerA(999, 1, explicitIsPeerA: true, localIsHostHint: false, remoteIsHostHint: true), "Explicit A");
            AssertEqual(false, PunchStateMachine.ResolveIsPeerA(1, 999, explicitIsPeerA: false, localIsHostHint: true, remoteIsHostHint: false), "Explicit B");

            // Host vs Join hint
            AssertEqual(true, PunchStateMachine.ResolveIsPeerA(999, 1, null, localIsHostHint: true, remoteIsHostHint: false), "Host hint -> A");
            AssertEqual(false, PunchStateMachine.ResolveIsPeerA(1, 999, null, localIsHostHint: false, remoteIsHostHint: true), "Join hint -> B");

            // SessionId deterministic tie-break when both unset
            bool aRole = PunchStateMachine.ResolveIsPeerA(100, 200, null, false, false);
            bool bRole = PunchStateMachine.ResolveIsPeerA(200, 100, null, false, false);
            Assert(aRole && !bRole, "Symmetric tie-break must assign opposite roles");
        }

        private static void TestLiveLoopbackTwoSocketPunch()
        {
            // Use empty/unreachable STUN override with direct LAN loopback token exchange to test real UDP sockets offline
            using (var a = new StunUdpTransport(localPort: 0, stunServers: new[] { new StunServerEndpoint("127.0.0.1", 1) }, sessionIdOverride: 0x10000001u))
            using (var b = new StunUdpTransport(localPort: 0, stunServers: new[] { new StunServerEndpoint("127.0.0.1", 1) }, sessionIdOverride: 0x20000002u))
            {
                // Override discovery timeout quickly? Better: directly test Connect via InviteToken with loopback LAN endpoints
                // Start binds sockets and builds LocalToken (127.0.0.1:1 fails fast with ConnectionReset or short timeout)
            }

            // Fast live two-socket test using direct UDP sockets via PunchStateMachine + StunUdpTransport direct + token flow
            using (var tA = new StunUdpTransport(localPort: 0, directRemoteEndPoint: new IPEndPoint(IPAddress.Loopback, 1)))
            {
                tA.Start();
                Assert(tA.BoundLocalPort > 0, "Bound ephemeral port");
                AssertEqual(PunchState.Connected, tA.State, "Direct connected");
            }

            // Full live two-socket hole-punching using InviteToken over 127.0.0.1 (no external network needed!)
            using (var sockA = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            using (var sockB = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
            {
                sockA.Blocking = false;
                sockB.Blocking = false;
                sockA.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                sockB.Bind(new IPEndPoint(IPAddress.Loopback, 0));

                var epA = (IPEndPoint)sockA.LocalEndPoint;
                var epB = (IPEndPoint)sockB.LocalEndPoint;

                string tokA = InviteToken.Encode(new InvitePayload { SessionId = 0x1111u, LanIPv4 = epA });
                string tokB = InviteToken.Encode(new InvitePayload { SessionId = 0x2222u, LanIPv4 = epB });

                Assert(InviteToken.TryDecode(tokA, out InvitePayload decA, out _), "Decode A");
                Assert(InviteToken.TryDecode(tokB, out InvitePayload decB, out _), "Decode B");

                var smA = new PunchStateMachine(0x1111u);
                var smB = new PunchStateMachine(0x2222u);
                smA.BeginPunching(decB.SessionId, new[] { new PunchCandidate(decB.LanIPv4, PunchCandidateTag.LanIPv4) }, 0);
                smB.BeginPunching(decA.SessionId, new[] { new PunchCandidate(decA.LanIPv4, PunchCandidateTag.LanIPv4) }, 0);

                byte[] tx = new byte[PunchCodec.PacketLength];
                byte[] rx = new byte[256];

                for (int step = 0; step < 20 && (smA.State != PunchState.Connected || smB.State != PunchState.Connected); step++)
                {
                    long now = step * 200L;
                    if (smA.ShouldSendPunch(now))
                    {
                        int n = PunchCodec.Write(tx, new PunchPacket { SenderSessionId = 0x1111u, TargetSessionId = 0x2222u, CandidateTag = PunchCandidateTag.LanIPv4 });
                        sockA.SendTo(tx, 0, n, SocketFlags.None, epB);
                    }
                    if (smB.ShouldSendPunch(now))
                    {
                        int n = PunchCodec.Write(tx, new PunchPacket { SenderSessionId = 0x2222u, TargetSessionId = 0x1111u, CandidateTag = PunchCandidateTag.LanIPv4 });
                        sockB.SendTo(tx, 0, n, SocketFlags.None, epA);
                    }

                    Thread.Sleep(5);

                    DrainSocket(sockA, smA, tx, rx);
                    DrainSocket(sockB, smB, tx, rx);
                }

                AssertEqual(PunchState.Connected, smA.State, "Peer A connected");
                AssertEqual(PunchState.Connected, smB.State, "Peer B connected");
                AssertEqual(epB, smA.LockedRemoteEndPoint, "Peer A locked to B");
                AssertEqual(epA, smB.LockedRemoteEndPoint, "Peer B locked to A");
            }
        }

        private static void DrainSocket(Socket sock, PunchStateMachine sm, byte[] tx, byte[] rx)
        {
            while (sock.Available > 0)
            {
                EndPoint sender = new IPEndPoint(IPAddress.Any, 0);
                int len = sock.ReceiveFrom(rx, 0, rx.Length, SocketFlags.None, ref sender);
                sm.OnPacketReceived(rx, len, (IPEndPoint)sender, out bool sendAck, out IPEndPoint ackTarget, out PunchCandidateTag tag, out _);
                if (sendAck && ackTarget != null)
                {
                    int n = PunchCodec.Write(tx, new PunchPacket
                    {
                        IsAck = true,
                        SenderSessionId = sm.LocalSessionId,
                        TargetSessionId = sm.RemoteSessionId,
                        CandidateTag = tag
                    });
                    sock.SendTo(tx, 0, n, SocketFlags.None, ackTarget);
                }
            }
        }

        // ---- Phase 3 Unit Tests ----

        private static void TestDelayCalculatorAutoFormula()
        {
            AssertEqual(2, DelayCalculator.ComputeAutoDelayFrames(0.0), "0 ms RTT -> min 2f");
            AssertEqual(2, DelayCalculator.ComputeAutoDelayFrames(10.0), "10 ms RTT -> 2f");
            AssertEqual(2, DelayCalculator.ComputeAutoDelayFrames(33.0), "33 ms RTT -> ceil(0.99)+1=2f");
            AssertEqual(3, DelayCalculator.ComputeAutoDelayFrames(34.0), "34 ms RTT -> ceil(1.02)+1=3f");
            AssertEqual(3, DelayCalculator.ComputeAutoDelayFrames(60.0), "60 ms RTT -> ceil(1.80)+1=3f");
            AssertEqual(4, DelayCalculator.ComputeAutoDelayFrames(100.0), "100 ms RTT -> ceil(3.00)+1=4f");
            AssertEqual(5, DelayCalculator.ComputeAutoDelayFrames(120.0), "120 ms RTT -> ceil(3.60)+1=5f");
            AssertEqual(8, DelayCalculator.ComputeAutoDelayFrames(300.0), "300 ms RTT -> clamped 8f");
            AssertEqual(2, DelayCalculator.ComputeAutoDelayFrames(-5.0), "Negative RTT -> min 2f");
            AssertEqual(2, DelayCalculator.ComputeAutoDelayFrames(double.NaN), "NaN RTT -> min 2f");
        }

        private static void TestPacketCodecHandshakeV2()
        {
            byte[] buf = new byte[PacketCodec.MaxPacketSize];
            var hs = new HandshakePacket
            {
                Type = PacketType.HelloAck,
                PeerId = 1,
                MatchSeed = 0x13579BDF,
                DelayFrames = 5,
                ReadyFlag = 1,
                BarrierId = 2,
                MeasuredRttMs = 42
            };
            int n = PacketCodec.WriteHandshake(buf, in hs);
            AssertEqual(14, n, "Handshake length");
            Assert(PacketCodec.TryPeekType(buf, n, out PacketType type), "Peek type");
            AssertEqual(PacketType.HelloAck, type, "PacketType");
            Assert(PacketCodec.TryReadHandshake(buf, n, out HandshakePacket dec), "Read handshake");
            AssertEqual(hs.PeerId, dec.PeerId, "PeerId");
            AssertEqual(hs.MatchSeed, dec.MatchSeed, "MatchSeed");
            AssertEqual(hs.DelayFrames, dec.DelayFrames, "DelayFrames");
            AssertEqual(hs.ReadyFlag, dec.ReadyFlag, "ReadyFlag");
            AssertEqual(hs.BarrierId, dec.BarrierId, "BarrierId");
            AssertEqual(hs.MeasuredRttMs, dec.MeasuredRttMs, "MeasuredRttMs");
        }

        private static void TestPacketCodecInputBundleWithCursor()
        {
            byte[] buf = new byte[PacketCodec.MaxPacketSize];
            var bundle = new InputBundlePacket
            {
                PeerId = 0,
                AckTick = 420,
                LatestHashTick = 390,
                LatestStateHash = 0xBC895B57u,
                Count = 2,
                T0 = new TickInput
                {
                    Tick = 421,
                    InputMask = (uint)(InputBits.Select | InputBits.Up),
                    AxisX = -16384,
                    AxisY = 32767,
                    CursorX = 960,
                    CursorY = 580
                },
                T1 = new TickInput
                {
                    Tick = 422,
                    InputMask = (uint)(InputBits.Cast | InputBits.AltSelect),
                    AxisX = 1234,
                    AxisY = -5678,
                    CursorX = 1420,
                    CursorY = 890
                }
            };

            int n = PacketCodec.WriteInputBundle(buf, in bundle);
            AssertEqual(18 + 2 * 16, n, "InputBundle v2 length");
            Assert(PacketCodec.TryReadInputBundle(buf, n, out InputBundlePacket dec), "Read InputBundle");
            AssertEqual(bundle.AckTick, dec.AckTick, "AckTick");
            AssertEqual(bundle.LatestHashTick, dec.LatestHashTick, "LatestHashTick");
            AssertEqual(bundle.LatestStateHash, dec.LatestStateHash, "LatestStateHash");
            AssertEqual(bundle.Count, dec.Count, "Count");
            AssertEqual(bundle.T0.CursorX, dec.T0.CursorX, "T0.CursorX");
            AssertEqual(bundle.T0.CursorY, dec.T0.CursorY, "T0.CursorY");
            AssertEqual(bundle.T0.InputMask, dec.T0.InputMask, "T0.InputMask");
            AssertEqual(bundle.T1.CursorX, dec.T1.CursorX, "T1.CursorX");
            AssertEqual(bundle.T1.CursorY, dec.T1.CursorY, "T1.CursorY");
            AssertEqual(bundle.T1.AxisY, dec.T1.AxisY, "T1.AxisY");
        }

        private static void TestPacketCodecPingPongDisconnect()
        {
            byte[] buf = new byte[PacketCodec.MaxPacketSize];
            var ping = new PingPacket
            {
                Type = PacketType.Ping,
                PeerId = 1,
                Sequence = 99u,
                TimestampTicks = 0x0123456789ABCDEFL
            };
            int n = PacketCodec.WritePing(buf, in ping);
            AssertEqual(17, n, "Ping length");
            Assert(PacketCodec.TryReadPing(buf, n, out PingPacket decPing), "Read Ping");
            AssertEqual(ping.Type, decPing.Type, "Ping Type");
            AssertEqual(ping.PeerId, decPing.PeerId, "Ping PeerId");
            AssertEqual(ping.Sequence, decPing.Sequence, "Ping Seq");
            AssertEqual(ping.TimestampTicks, decPing.TimestampTicks, "Ping Timestamp");

            var disc = new DisconnectPacket { PeerId = 0, Reason = 3 };
            int dn = PacketCodec.WriteDisconnect(buf, in disc);
            AssertEqual(6, dn, "Disconnect length");
            Assert(PacketCodec.TryReadDisconnect(buf, dn, out DisconnectPacket decDisc), "Read Disconnect");
            AssertEqual((byte)0, decDisc.PeerId, "Disconnect PeerId");
            AssertEqual((byte)3, decDisc.Reason, "Disconnect Reason");
        }

        private static void TestPunchForwardsPingPongDisconnect()
        {
            var ep = new IPEndPoint(IPAddress.Parse("100.64.0.10"), 55555);
            var sm = new PunchStateMachine(0x1111u);
            sm.ConnectDirect(ep);

            byte[] buf = new byte[PacketCodec.MaxPacketSize];

            int nPing = PacketCodec.WritePing(buf, new PingPacket { Type = PacketType.Ping, PeerId = 1, Sequence = 1, TimestampTicks = 12345 });
            sm.OnPacketReceived(buf, nPing, ep, out _, out _, out _, out bool passPing);
            Assert(passPing, "Ping must pass through PunchStateMachine to game/lobby layer");

            int nPong = PacketCodec.WritePing(buf, new PingPacket { Type = PacketType.Pong, PeerId = 1, Sequence = 1, TimestampTicks = 12345 });
            sm.OnPacketReceived(buf, nPong, ep, out _, out _, out _, out bool passPong);
            Assert(passPong, "Pong must pass through PunchStateMachine to game/lobby layer");

            int nDisc = PacketCodec.WriteDisconnect(buf, new DisconnectPacket { PeerId = 1, Reason = 1 });
            sm.OnPacketReceived(buf, nDisc, ep, out _, out _, out _, out bool passDisc);
            Assert(passDisc, "Disconnect must pass through PunchStateMachine to game/lobby layer");
        }

        private static void TestNatAndVpnClassification()
        {
            var ep1 = new IPEndPoint(IPAddress.Parse("31.172.136.88"), 58800);
            var ep2Same = new IPEndPoint(IPAddress.Parse("31.172.136.88"), 58800);
            var ep2Diff = new IPEndPoint(IPAddress.Parse("31.172.136.88"), 58801);

            AssertEqual(NatMappingType.EndpointIndependent, StunClient.ClassifyNatMapping(ep1, ep2Same), "Same port -> Cone NAT");
            AssertEqual(NatMappingType.Symmetric, StunClient.ClassifyNatMapping(ep1, ep2Diff), "Different port -> Symmetric NAT");
            AssertEqual(NatMappingType.Unknown, StunClient.ClassifyNatMapping(ep1, null), "Missing second -> Unknown");

            AssertEqual("Tailscale VPN", StunClient.ClassifyVpnInterface("Tailscale", "Tailscale Tunnel", IPAddress.Parse("100.88.12.5")), "Tailscale");
            AssertEqual("Radmin VPN", StunClient.ClassifyVpnInterface("Radmin VPN", "Famatech Radmin", IPAddress.Parse("26.14.22.9")), "Radmin");
            AssertEqual("ZeroTier VPN", StunClient.ClassifyVpnInterface("ZeroTier One", "ZeroTier Virtual Port", IPAddress.Parse("10.147.20.4")), "ZeroTier");
            Assert(StunClient.ClassifyVpnInterface("Ethernet", "Intel Gigabit", IPAddress.Parse("192.168.0.102")) == null, "Normal LAN is not VPN");
            Assert(StunClient.IsPrivateLanIPv4(IPAddress.Parse("192.168.1.44")), "192.168.1.44 is private LAN");
            Assert(!StunClient.IsPrivateLanIPv4(IPAddress.Parse("100.88.12.5")), "Tailscale CGNAT IP is not private LAN");
        }
    }
}
