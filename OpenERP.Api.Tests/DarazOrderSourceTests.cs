using OpenERP.Api.Erp;
using OpenERP.Api.Orders.Sources;

namespace OpenERP.Api.Tests;

public sealed class DarazOrderSourceTests() : LazadaFamilyOrderSourceTests(DarazOrderSource.PlatformName, "daraz")
{
    private protected override IPlatformOrderSource Create(IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time) =>
        new DarazOrderSource(agent, tokens, time);
}
