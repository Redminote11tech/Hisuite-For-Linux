using System.Security.Cryptography;
using Xunit;

namespace HiSuitePort.Core.Tests;

public class PimTests
{
    private static (MockAgent Device, HiSuiteClient Client) MakeClient()
    {
        var device = new MockAgent();
        var t = Transport.Connect("127.0.0.1", device.Port);
        var cl = new HiSuiteClient(t);
        cl.Connect(MockAgent.DeviceCode);
        return (device, cl);
    }

    [Fact]
    public void SmsList_ParsesEntries()
    {
        var (_, cl) = MakeClient();
        var sms = cl.Session!.GetSms();
        Assert.Equal(2, sms.Count);
        Assert.Equal("+8613800000000", sms[0].Address);
        Assert.Equal("hello", sms[0].Body);
        Assert.Equal(1, sms[0].SmsType);
    }

    [Fact]
    public void Contacts_MultiBatchDump()
    {
        var (_, cl) = MakeClient();
        var contacts = cl.Session!.GetAllContacts();
        Assert.Equal(2, contacts.Count);
        Assert.Equal("Ada Lovelace", contacts[0].DisplayName);
        Assert.Equal("+15550001", contacts[0].Phones.Single());
        Assert.Equal("Alan Turing", contacts[1].DisplayName);
        Assert.Equal("alan@example.com", contacts[1].Emails.Single());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ContactsRetainEarlyBatchesAndRenewClosedReportPolls(bool early, bool renew)
    {
        using var agent = new MockAgent { ContactsBeforeAck = early, ContactsNeedSecondPoll = renew };
        using var transport = Transport.Connect("127.0.0.1", agent.Port);
        var client = new HiSuiteClient(transport); client.Connect(MockAgent.DeviceCode);
        var contacts = client.Session!.GetAllContacts();
        Assert.Equal(new long[] { 1, 2 }, contacts.Select(c => c.Id));
        if (renew) Assert.True(agent.PushPolls >= 2);
    }

    [Fact]
    public void ContactGroups_Parsed()
    {
        var (_, cl) = MakeClient();
        var groups = cl.Session!.GetContactGroups();
        Assert.Single(groups);
        Assert.Equal("Family", groups[0].Title);
        Assert.Equal(7, groups[0].Id);
    }

    [Fact]
    public void DeleteContacts_Accepted()
    {
        var (_, cl) = MakeClient();
        cl.Session!.DeleteContacts(new long[] { 1, 2, 3 });   // no exception = status 1
    }

    [Fact]
    public void AppList_Parsed()
    {
        var (_, cl) = MakeClient();
        var apps = cl.Session!.GetApps();
        Assert.Equal(2, apps.Count);
        Assert.Equal("Demo App", apps[0].Label);
        Assert.Equal("com.example.demo", apps[0].Package);
        Assert.Equal("1.2.3", apps[0].Version);
        Assert.Equal("1048576", apps[0].Size);
    }

    [Fact]
    public void AppIcon_Parsed()
    {
        var (_, cl) = MakeClient();
        byte[]? icon = cl.Session!.GetAppIcon("com.example.demo");
        Assert.NotNull(icon);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, icon);
    }
}
