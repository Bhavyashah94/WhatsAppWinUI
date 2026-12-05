using Microsoft.VisualStudio.TestTools.UnitTesting;
using WhatsApp.Protocol.Binary.Stanzas;

namespace WhatsApp.Calling.Tests;

[TestClass]
public sealed class MediaPipelinesTests
{
    [TestMethod]
    public void JitterBuffer_WraparoundOrderingAndOverflow_PreserveModularSequenceOrder()
    {
        var jb = new JitterBuffer(maxDepth: 4);

        // Out-of-order across 65535 -> 0 wraparound
        jb.Push(65534, [1]);
        jb.Push(0, [3]);
        jb.Push(65535, [2]);
        jb.Push(1, [4]);
        Assert.AreEqual(4, jb.Count);

        // Pushing seq=2 should evict oldest (65534), NOT 0!
        jb.Push(2, [5]);
        Assert.AreEqual(4, jb.Count);

        var popped = new List<(ushort Seq, byte Val)>();
        while (jb.TryPopNext(out ushort seq, out byte[] payload))
        {
            popped.Add((seq, payload[0]));
        }

        CollectionAssert.AreEqual(
            new (ushort, byte)[] { (65535, 2), (0, 3), (1, 4), (2, 5) },
            popped);

        Assert.IsFalse(jb.TryPopNext(out ushort emptySeq, out byte[] emptyPayload));
        Assert.AreEqual((ushort)0, emptySeq);
        Assert.AreEqual(0, emptyPayload.Length);
        Assert.ThrowsException<ArgumentNullException>(() => jb.Push(10, null!));
    }

    [TestMethod]
    public void H264Packetizer_ContainsIdr_HandlesAnnexB_FuA_And_StapA()
    {
        Assert.IsFalse(H264Packetizer.ContainsIdr(ReadOnlySpan<byte>.Empty));
        Assert.IsTrue(H264Packetizer.ContainsIdr([0x00, 0x00, 0x01, 0x65])); // 3-byte start code, len 4
        Assert.IsTrue(H264Packetizer.ContainsIdr([0x00, 0x00, 0x00, 0x01, 0x65, 0x88]));
        Assert.IsFalse(H264Packetizer.ContainsIdr([0x00, 0x00, 0x00, 0x01, 0x41, 0x9A]));

        // FU-A IDR (type 28 indicator, type 5 in FU header)
        Assert.IsTrue(H264Packetizer.ContainsIdr([0x7C, 0x85, 0x11]));
        Assert.IsFalse(H264Packetizer.ContainsIdr([0x7C, 0x81, 0x11]));

        // STAP-A (type 24): SPS (len 2: 0x67 0x42) + IDR (len 2: 0x65 0x88)
        byte[] stapWithIdr = [0x78, 0x00, 0x02, 0x67, 0x42, 0x00, 0x02, 0x65, 0x88];
        Assert.IsTrue(H264Packetizer.ContainsIdr(stapWithIdr));

        byte[] stapWithoutIdr = [0x78, 0x00, 0x02, 0x67, 0x42, 0x00, 0x02, 0x68, 0xCE];
        Assert.IsFalse(H264Packetizer.ContainsIdr(stapWithoutIdr));
    }

    [TestMethod]
    public void H264Packetizer_And_Depacketizer_RoundTripLargeAnnexB_And_StapA()
    {
        Assert.AreEqual(0, H264Packetizer.PacketizeNalu(ReadOnlySpan<byte>.Empty).Count);

        // Large Annex-B access unit: SPS + PPS + 2600-byte IDR
        byte[] sps = [0x67, 0x42, 0xE0, 0x1E];
        byte[] pps = [0x68, 0xCE, 0x3C, 0x80];
        byte[] idrBody = Enumerable.Range(0, 2600).Select(i => (byte)(i & 0xFF)).ToArray();
        byte[] annexB = [
            0x00, 0x00, 0x00, 0x01, .. sps,
            0x00, 0x00, 0x00, 0x01, .. pps,
            0x00, 0x00, 0x00, 0x01, 0x65, .. idrBody
        ];

        IReadOnlyList<byte[]> packets = H264Packetizer.PacketizeNalu(annexB);
        Assert.IsTrue(packets.Count >= 5); // SPS + PPS + >=3 FU-A fragments
        CollectionAssert.AreEqual(sps, packets[0]);
        CollectionAssert.AreEqual(pps, packets[1]);
        Assert.AreEqual(28, packets[2][0] & 0x1F); // FU-A indicator
        Assert.AreEqual(5, packets[2][1] & 0x1F);  // IDR NAL type preserved (not 0!)
        Assert.IsTrue(H264Packetizer.ContainsIdr(packets[2]));

        var depkt = new H264Depacketizer();
        byte[]? reassembledIdr = null;
        ushort seq = 100;
        for (int i = 2; i < packets.Count; i++)
        {
            byte[]? res = depkt.Push(seq++, 90_000, packets[i]);
            if (i < packets.Count - 1)
            {
                Assert.IsNull(res);
            }
            else
            {
                reassembledIdr = res;
            }
        }

        Assert.IsNotNull(reassembledIdr);
        CollectionAssert.AreEqual((byte[])[0x00, 0x00, 0x00, 0x01, 0x65, .. idrBody], reassembledIdr);

        // STAP-A reassembly & malformed rejection
        byte[] stapA = [0x78, 0x00, 0x04, .. sps, 0x00, 0x04, .. pps];
        byte[]? unpackedStap = depkt.Push(200, 90_000, stapA);
        Assert.IsNotNull(unpackedStap);
        CollectionAssert.AreEqual((byte[])[0x00, 0x00, 0x00, 0x01, .. sps, 0x00, 0x00, 0x00, 0x01, .. pps], unpackedStap);
        Assert.IsNull(depkt.Push(201, 90_000, [0x78, 0x00, 0x10, 0x67])); // truncated length

        // FU-A packet loss drops incomplete frame cleanly
        Assert.IsNull(depkt.Push(300, 90_000, packets[2]));
        Assert.IsNull(depkt.Push(302, 90_000, packets[4])); // skipped seq 301
    }

    [TestMethod]
    public void CallEngine_LargeFragmentedIdrVideo_ReassemblesSingleKeyframeOutput()
    {
        byte[] callKey = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var ep = new RelayEndpoint(1, "bom1", 0, 0, true, [127, 0, 0, 1, 0x0D, 0x96], [new RelayAddress(0, "127.0.0.1", null, 3478)], 10);
        var callerCfg = new CallEngineConfig("CID-VID", "111@lid", "222@lid", callKey, ep, [1, 2], new byte[16], EnableSframe: true, VideoEnabled: true);
        var calleeCfg = new CallEngineConfig("CID-VID", "222@lid", "111@lid", callKey, ep, [1, 2], new byte[16], EnableSframe: true, VideoEnabled: true);
        byte[] tx = Enumerable.Repeat((byte)0x77, 12).ToArray();

        var caller = new CallEngine(callerCfg, () => tx);
        var callee = new CallEngine(calleeCfg, () => tx);
        caller.Start(100);
        callee.Start(100);
        _ = caller.PollOutputs();
        _ = callee.PollOutputs();

        byte[] allocSuccess = StunRelayCodec.EncodeStunRequest(StunRelayCodec.MsgAllocateSuccess, tx, ReadOnlySpan<byte>.Empty);
        caller.HandleUdpPacket(allocSuccess, 120);
        callee.HandleUdpPacket(allocSuccess, 120);
        _ = caller.PollOutputs();
        _ = callee.PollOutputs();

        byte[] largeIdr = [0x00, 0x00, 0x00, 0x01, 0x65, .. Enumerable.Range(0, 2500).Select(i => (byte)(i & 0xFF))];
        caller.SendVideoFrame(new VideoFrame(largeIdr, 90_000, IsKeyframe: true), 200);

        SendUdpOutput[] pkts = caller.PollOutputs().OfType<SendUdpOutput>().ToArray();
        Assert.IsTrue(pkts.Length >= 3);

        foreach (SendUdpOutput pkt in pkts)
        {
            callee.HandleUdpPacket(pkt.Datagram, 210);
        }

        DecodedVideoOutput videoOut = callee.PollOutputs().OfType<DecodedVideoOutput>().Single();
        Assert.IsTrue(videoOut.Frame.IsKeyframe);
        CollectionAssert.AreEqual(largeIdr, videoOut.Frame.AnnexBOrAccessUnit);
    }

    [TestMethod]
    public void PassThroughAudioCodec_RoundTripsPcm16AndEmpty()
    {
        var codec = new PassThroughAudioCodec();
        Assert.AreEqual(0, codec.EncodePcm16(ReadOnlySpan<short>.Empty).Length);
        Assert.AreEqual(0, codec.DecodePcm16(ReadOnlySpan<byte>.Empty).Length);

        short[] samples = [short.MinValue, -1234, 0, 1234, short.MaxValue];
        byte[] encoded = codec.EncodePcm16(samples);
        short[] decoded = codec.DecodePcm16(encoded);
        CollectionAssert.AreEqual(samples, decoded);
    }
}
