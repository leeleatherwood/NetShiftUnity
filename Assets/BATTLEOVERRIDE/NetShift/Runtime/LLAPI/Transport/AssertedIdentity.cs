// [NetShift LLAPI]
namespace BATTLEOVERRIDE.NetShift.LLAPI.Transport
{
    /// <summary>
    /// Where an <see cref="AssertedIdentity"/> came from. Determines how much the application
    /// layer should trust it - see NetShiftServer.HandleAuth, which prefers this over the
    /// client's own claimed PlayerId whenever a transport asserts one. Mirrors the Rust-side
    /// enum in NetShiftCore/src/transport/mod.rs; the numeric values must match
    /// netshift_query_asserted_identity's out_provenance encoding.
    /// </summary>
    public enum IdentityProvenance
    {
        SteamId = 0,
        NetcodeClientId = 1,
    }

    /// <summary>
    /// An identity the transport itself vouches for on a given connection, as opposed to one
    /// merely claimed by the client in its own AuthMessage. <see cref="Value"/> is opaque outside
    /// its <see cref="Provenance"/> - e.g. a raw SteamID64 or a netcode.io client_id.
    /// </summary>
    public readonly struct AssertedIdentity
    {
        public readonly ulong Value;
        public readonly IdentityProvenance Provenance;

        public AssertedIdentity(ulong value, IdentityProvenance provenance)
        {
            Value = value;
            Provenance = provenance;
        }
    }
}
