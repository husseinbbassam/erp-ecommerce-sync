using System.ComponentModel.DataAnnotations;
using CommerceSync;

namespace UnitTests;

public class SyncOptionsTests
{
    [Theory]
    [InlineData(10, false)]
    [InlineData(11, true)]
    public void Lease_must_outlast_two_http_timeouts(int leaseSeconds, bool valid)
    {
        var options = new SyncOptions
        {
            Database = "Host=x", ErpUrl = new Uri("http://erp.test"), ShopUrl = new Uri("http://shop.test"),
            HttpTimeout = TimeSpan.FromSeconds(5), Lease = TimeSpan.FromSeconds(leaseSeconds)
        };

        Assert.Equal(valid, Validator.TryValidateObject(options, new ValidationContext(options), null, true));
    }
}
