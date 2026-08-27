// [NetShift LLAPI]
using BATTLEOVERRIDE.NetShift.LLAPI.Entities;
namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{

    public interface IAddressableTransport
    {

        string GetRemoteAddress(uint connectionId);
    }
}

