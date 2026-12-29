using System.Buffers.Binary;
using System.Net;
using System.Text;
using MailNetworkLab.Scenarios;

namespace MailNetworkLab.Servers;

/// <summary>Nonrecursive UDP DNS fixture. It only serves the lab's .test names.</summary>
internal static class DnsFixture
{
    public static byte[]? Answer(ReadOnlySpan<byte> query, EffectiveFaults faults, IPAddress address)
    {
        if (query.Length is < 17 or > 512 ||
            (query[2] & 0xF8) != 0 || BinaryPrimitives.ReadUInt16BigEndian(query[4..]) != 1)
        {
            return null;
        }

        var name = new StringBuilder();
        var offset = 12;
        while (offset < query.Length && query[offset] != 0)
        {
            var count = query[offset++];
            if (count > 63 || offset + count >= query.Length || offset + count > 267)
            {
                return null;
            }

            name.Append(Encoding.ASCII.GetString(query.Slice(offset, count))).Append('.');
            offset += count;
        }

        if (offset + 5 > query.Length)
        {
            return null;
        }

        offset++;
        var type = BinaryPrimitives.ReadUInt16BigEndian(query[offset..]);
        if (BinaryPrimitives.ReadUInt16BigEndian(query[(offset + 2)..]) != 1)
        {
            return null;
        }

        var questionEnd = offset + 4;
        var host = name.ToString().ToLowerInvariant();
        var known = host is "mail.test." or "control.test." or "blocked.test.";
        var targeted = host == "blocked.test.";
        if (targeted && faults.Has(Fault.DnsTimeout))
        {
            return null;
        }

        var exists = known && !(targeted && faults.Has(Fault.DnsNxdomain));
        var resolved = address.GetAddressBytes();
        if (targeted && faults.Has(Fault.DnsRedirect))
        {
            // The address remains inside the active lab subnet.
            resolved[3] = (byte)(resolved[3] + 1);
        }

        var hasRecord = exists && !(targeted && faults.Has(Fault.DnsNoData));
        byte[] payload = (hasRecord, type) switch
        {
            (true, 1) => resolved,
            (true, 15) => [0, 10, 4, (byte)'m', (byte)'a', (byte)'i', (byte)'l', 4, (byte)'t', (byte)'e', (byte)'s', (byte)'t', 0],
            _ => [],
        };
        var response = new byte[questionEnd + (payload.Length == 0 ? 0 : 12 + payload.Length)];
        query[..questionEnd].CopyTo(response);
        response.AsSpan(2, 10).Clear();
        response[2] = (byte)(0x84 | (query[2] & 1)); // QR, AA, echoed RD; no recursion.
        response[3] = exists ? (byte)0 : (byte)3;
        response[5] = 1;
        if (payload.Length > 0)
        {
            response[7] = 1;
            var answer = response.AsSpan(questionEnd);
            answer[0] = 0xC0;
            answer[1] = 12; // Name pointer to the already validated question.
            BinaryPrimitives.WriteUInt16BigEndian(answer[2..], type);
            BinaryPrimitives.WriteUInt16BigEndian(answer[4..], 1);
            // TTL remains zero: the same test name may be reused in the next run.
            BinaryPrimitives.WriteUInt16BigEndian(answer[10..], (ushort)payload.Length);
            payload.CopyTo(answer[12..]);
        }

        return response;
    }
}
