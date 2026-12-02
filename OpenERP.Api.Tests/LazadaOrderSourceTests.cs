using OpenERP.Api.Erp;
using OpenERP.Api.Orders.Sources;

namespace OpenERP.Api.Tests;

public sealed class LazadaOrderSourceTests() : LazadaFamilyOrderSourceTests(LazadaOrderSource.PlatformName, "lazada")
{
    private protected override IPlatformOrderSource Create(IPlatformAgentApiClient agent, IErpTokenStore tokens, TimeProvider time) =>
        new LazadaOrderSource(agent, tokens, time);
}
