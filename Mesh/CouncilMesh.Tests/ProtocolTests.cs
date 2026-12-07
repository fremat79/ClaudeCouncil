using System.Text.Json;
using CouncilMesh.Core;
using CouncilMesh.Core.Protocol;

namespace CouncilMesh.Tests;

public class NamingTests
{
    [Theory]
    [InlineData("REL.OPS", true)]
    [InlineData("REL-2.DEV_BE", true)]
    [InlineData("REL", false)]
    [InlineData("A.B.C", false)]
    [InlineData("REL.", false)]
    [InlineData("REL.O PS", false)]
    [InlineData("../x.y", false)]
    [InlineData(null, false)]
    public void IsValidAddress(string? address, bool expected) => Assert.Equal(expected, Naming.IsValidAddress(address));

    [Fact]
    public void SessionName_IsAValidAddress() => Assert.True(Naming.IsValidAddress(Naming.SessionName("REL", "OPS")));
}

public class EnvelopeTests
{
    [Fact]
    public void RoundTrip_KeepsHeaderAndBody()
    {
        var e = Envelope.Create(MessageTypes.MsgSend, new MsgSendBody("REL.OPS", "REL.LEAD", "build #42 is green", "b42"),
            council: "REL", from: "REL.OPS", to: "REL.LEAD");

        var back = Envelope.Deserialize(e.Serialize());

        Assert.Equal(e.Id, back.Id);
        Assert.Equal(MessageTypes.MsgSend, back.Type);
        Assert.Equal("REL", back.Council);
        Assert.Equal(new MsgSendBody("REL.OPS", "REL.LEAD", "build #42 is green", "b42"), back.BodyAs<MsgSendBody>());
    }

    [Fact]
    public void Serialize_UsesCamelCaseAndOmitsNulls()
    {
        var json = Envelope.Create(MessageTypes.Ack, new AckBody("x")).Serialize();
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("type", out _));
        Assert.False(doc.RootElement.TryGetProperty("corr", out _));
    }

    [Fact]
    public void Deserialize_RejectsOtherVersions()
    {
        var ex = Assert.Throws<ProtocolException>(() => Envelope.Deserialize("""{"v":2,"id":"a","type":"ack"}"""));
        Assert.Equal("bad_version", ex.Code);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"v":1,"id":"a"}""")]
    public void Deserialize_RejectsGarbage(string json)
        => Assert.Equal("bad_json", Assert.Throws<ProtocolException>(() => Envelope.Deserialize(json)).Code);

    [Fact]
    public void BodyAs_MalformedBody_IsABadRequest()
    {
        var e = Envelope.Deserialize("""{"v":1,"id":"a","type":"msg.send","body":{"from":42}}""");
        Assert.Equal("bad_request", Assert.Throws<ProtocolException>(() => e.BodyAs<MsgSendBody>()).Code);
    }

    [Fact]
    public void Reply_CorrelatesWithTheRequest()
    {
        var request = Envelope.Create(MessageTypes.MembersList, new MembersListBody("REL.OPS"), council: "REL");
        var reply = request.ErrorReply("forbidden", "no");
        Assert.Equal(request.Id, reply.Corr);
        Assert.Equal("REL", reply.Council);
        Assert.Equal("forbidden", reply.BodyAs<ErrorBody>().Code);
    }
}
