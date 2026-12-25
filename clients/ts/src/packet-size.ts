/** The largest a packet can be in MQTT: a byte, a length of four bytes, and what that length can say at most. */
export const largestPacket = 268_435_460;

/**
 * Follows the packets in what arrives on a connection, and finds the first one that is larger than the client accepts
 * as soon as its length is there. MQTT.js looks at the size of a packet only once it has all of it.
 */
export class PacketSizes {
  /** What is left of the packet that is arriving; 0 while its length is not known yet. */
  private left = 0;
  /** The bytes read of the packet's type and length so far. */
  private header = 0;
  private length = 0;

  constructor(private readonly largest: number) {}

  /** Takes the next bytes. Returns the size of the first packet that is too large, if one is. */
  tooLarge(bytes: Uint8Array): number | undefined {
    for (let at = 0; at < bytes.length; ) {
      if (this.left > 0) {
        const taken = Math.min(this.left, bytes.length - at);
        this.left -= taken;
        at += taken;
        continue;
      }

      const byte = bytes[at++]!;
      if (this.header++ === 0) continue; // the packet's type

      this.length += (byte & 0x7f) * 128 ** (this.header - 2);
      const size = this.header + this.length;
      if (size > this.largest) return size;

      // A length has four bytes at most. MQTT.js ends the connection at one that goes on.
      if (byte >= 0x80 && this.header < 5) continue;
      this.left = this.length;
      this.header = 0;
      this.length = 0;
    }

    return undefined;
  }
}
