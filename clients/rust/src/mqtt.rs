//! The part of MQTT 5 the client needs: how its packets are written and read. Nothing here knows of a connection.
//!
//! A server's packets are read leniently: what the client has no use for is passed over, not checked.

use bytes::{Buf, BufMut, Bytes, BytesMut};

const CONNECT: u8 = 0x10;
const CONNACK: u8 = 0x20;
const PUBLISH: u8 = 0x30;
const PUBACK: u8 = 0x40;
const PUBREC: u8 = 0x50;
const PUBREL: u8 = 0x60;
const PUBCOMP: u8 = 0x70;
const SUBSCRIBE: u8 = 0x82;
const SUBACK: u8 = 0x90;
const PINGREQ: u8 = 0xC0;
const PINGRESP: u8 = 0xD0;
const DISCONNECT: u8 = 0xE0;

const SERVER_KEEP_ALIVE: u8 = 0x13;
const REASON_STRING: u8 = 0x1F;
const RECEIVE_MAXIMUM: u8 = 0x21;
const MAXIMUM_QOS: u8 = 0x24;
const USER_PROPERTY: u8 = 0x26;
const MAXIMUM_PACKET_SIZE: u8 = 0x27;

/// What MQTT's strings and binary data can hold.
pub(crate) const MAX_STRING: usize = 65_535;
/// What a packet can hold behind its first bytes.
const MAX_PACKET: usize = 268_435_455;
/// The first reason code that is a refusal.
pub(crate) const FIRST_REFUSAL: u8 = 0x80;

/// What arrived is not MQTT 5, or a packet larger than the client accepts.
#[derive(Debug, PartialEq)]
pub(crate) struct Malformed;

/// A packet from the server.
#[derive(Debug, PartialEq)]
pub(crate) enum Packet {
    Connack(Answer),
    /// The packet id is 0 at `QoS` 0.
    Publish {
        qos: u8,
        packet_id: u16,
        payload: Bytes,
    },
    Puback(u16),
    Pubrec(u16, u8),
    Pubrel(u16),
    Pubcomp(u16),
    /// With the reason code of the one subscription there is.
    Suback(u16, u8),
    Pingresp,
    Disconnect(Answer),
    /// One the client has no use for.
    Other,
}

/// What the server says in a CONNACK or a DISCONNECT.
#[derive(Debug, Default, PartialEq)]
pub(crate) struct Answer {
    pub(crate) code: u8,
    pub(crate) server_keep_alive: Option<u16>,
    pub(crate) receive_maximum: Option<u16>,
    pub(crate) maximum_qos: Option<u8>,
    pub(crate) reason: Option<String>,
    pub(crate) user_properties: Vec<(String, String)>,
}

/// A reason code in words, with the server's own if it gave any.
pub(crate) fn describe(code: u8, reason: Option<&str>) -> String {
    let words = reason.filter(|reason| !reason.is_empty()).unwrap_or(match code {
        0x81 => "malformed packet",
        0x82 => "protocol error",
        0x84 => "unsupported protocol version",
        0x85 => "client identifier not valid",
        0x86 => "bad user name or password",
        0x87 => "not authorized",
        0x88 => "server unavailable",
        0x89 => "server busy",
        0x8A => "banned",
        0x95 => "packet too large",
        0x97 => "quota exceeded",
        0x9F => "connection rate exceeded",
        _ => return format!("0x{code:02X}"),
    });
    format!("{words} (0x{code:02X})")
}

// Writing

/// The strings are not longer than [`MAX_STRING`].
pub(crate) fn put_connect(
    out: &mut BytesMut,
    client_id: &str,
    username: &str,
    password: Option<&str>,
    keep_alive: u16,
    max_packet: u32,
) {
    let strings = [Some("MQTT"), Some(client_id), Some(username), password];
    let size: usize = strings.iter().flatten().map(|text| 2 + text.len()).sum();
    put_header(out, CONNECT, size + 10);
    put_string(out, "MQTT");
    out.put_u8(5);
    // A clean start and no session: the server remembers nothing of the client between connections.
    out.put_u8(0x80 | 0x02 | if password.is_some() { 0x40 } else { 0 });
    out.put_u16(keep_alive);
    out.put_u8(5); // the length of the properties
    out.put_u8(MAXIMUM_PACKET_SIZE);
    out.put_u32(max_packet);
    for text in strings[1..].iter().flatten() {
        put_string(out, text);
    }
}

pub(crate) fn put_subscribe(out: &mut BytesMut, packet_id: u16, topic: &str, qos: u8) {
    put_header(out, SUBSCRIBE, 6 + topic.len());
    out.put_u16(packet_id);
    out.put_u8(0);
    put_string(out, topic);
    out.put_u8(qos);
}

/// The `QoS` is 1 or 2, so there is a packet id. The payload is not longer than [`max_payload`] says.
pub(crate) fn put_publish(out: &mut BytesMut, topic: &str, payload: &[u8], qos: u8, packet_id: u16) {
    put_header(out, PUBLISH | qos << 1, 5 + topic.len() + payload.len());
    put_string(out, topic);
    out.put_u16(packet_id);
    out.put_u8(0);
    out.put_slice(payload);
}

/// The longest payload that MQTT can carry to a topic.
pub(crate) fn max_payload(topic: &str) -> usize {
    MAX_PACKET - 5 - topic.len()
}

pub(crate) fn put_puback(out: &mut BytesMut, packet_id: u16) {
    put_acknowledgement(out, PUBACK, packet_id);
}

pub(crate) fn put_pubrec(out: &mut BytesMut, packet_id: u16) {
    put_acknowledgement(out, PUBREC, packet_id);
}

pub(crate) fn put_pubrel(out: &mut BytesMut, packet_id: u16) {
    put_acknowledgement(out, PUBREL | 0x02, packet_id);
}

pub(crate) fn put_pubcomp(out: &mut BytesMut, packet_id: u16) {
    put_acknowledgement(out, PUBCOMP, packet_id);
}

pub(crate) fn put_pingreq(out: &mut BytesMut) {
    out.put_slice(&[PINGREQ, 0]);
}

pub(crate) fn put_disconnect(out: &mut BytesMut) {
    out.put_slice(&[DISCONNECT, 0]);
}

/// Says that all went well.
fn put_acknowledgement(out: &mut BytesMut, first: u8, packet_id: u16) {
    out.put_slice(&[first, 2]);
    out.put_u16(packet_id);
}

#[expect(clippy::cast_possible_truncation, reason = "seven bits at a time")]
fn put_header(out: &mut BytesMut, first: u8, mut size: usize) {
    out.reserve(5 + size);
    out.put_u8(first);
    while size > 127 {
        out.put_u8(size as u8 & 127 | 128);
        size >>= 7;
    }
    out.put_u8(size as u8);
}

#[expect(clippy::cast_possible_truncation, reason = "the caller has checked it")]
fn put_string(out: &mut BytesMut, text: &str) {
    out.put_u16(text.len() as u16);
    out.put_slice(text.as_bytes());
}

// Reading

/// Cuts what arrives into packets. A WebSocket message can hold several of them, or a part of one.
pub(crate) struct PacketReader {
    max_packet: usize,
    rest: BytesMut,
    current: Bytes,
}

impl PacketReader {
    /// A packet can have so many bytes, and no more.
    pub(crate) fn new(max_packet: usize) -> Self {
        Self { max_packet, rest: BytesMut::new(), current: Bytes::new() }
    }

    /// Takes the next part of what arrives, once [`next`](Self::next) has nothing more.
    pub(crate) fn add(&mut self, data: Bytes) {
        if self.rest.is_empty() {
            self.current = data;
        } else {
            self.rest.extend_from_slice(&data);
        }
    }

    /// The next packet, if all of it has arrived.
    pub(crate) fn next(&mut self) -> Result<Option<Packet>, Malformed> {
        if !self.rest.is_empty() {
            let Some(size) = self.packet_size(&self.rest)? else { return Ok(None) };
            if self.rest.len() < size {
                self.rest.reserve(size - self.rest.len());
                return Ok(None);
            }
            self.current = std::mem::take(&mut self.rest).freeze();
        }
        match self.packet_size(&self.current)? {
            Some(size) if self.current.len() >= size => read_packet(self.current.split_to(size)).map(Some),
            _ => {
                self.rest.extend_from_slice(&self.current);
                self.current.clear();
                Ok(None)
            }
        }
    }

    /// How many bytes the packet at the start has, once its header has arrived.
    fn packet_size(&self, data: &[u8]) -> Result<Option<usize>, Malformed> {
        let Some(mut rest) = data.get(1..) else { return Ok(None) };
        let before = rest.len();
        match get_variable(&mut rest) {
            Ok(body) => {
                let size = 1 + before - rest.len() + body;
                if size > self.max_packet { Err(Malformed) } else { Ok(Some(size)) }
            }
            Err(Malformed) if before < 4 => Ok(None),
            Err(Malformed) => Err(Malformed),
        }
    }
}

fn read_packet(mut packet: Bytes) -> Result<Packet, Malformed> {
    let first = packet.get_u8();
    get_variable(&mut packet)?;
    let mut body = packet;
    Ok(match first & 0xF0 {
        CONNACK => {
            get_u8(&mut body)?; // says whether there is a session, and there is none
            Packet::Connack(read_answer(body)?.ok_or(Malformed)?)
        }
        DISCONNECT => Packet::Disconnect(read_answer(body)?.unwrap_or_default()),
        PUBLISH => {
            get_binary(&mut body)?; // the topic: there is only the inbox
            let qos = first >> 1 & 3;
            let packet_id = if qos == 0 { 0 } else { get_u16(&mut body)? };
            let properties = get_variable(&mut body)?;
            get_slice(&mut body, properties)?;
            Packet::Publish { qos, packet_id, payload: body }
        }
        PUBACK => Packet::Puback(get_u16(&mut body)?),
        // The reason code is left out when all went well.
        PUBREC => Packet::Pubrec(get_u16(&mut body)?, body.first().copied().unwrap_or_default()),
        PUBREL => Packet::Pubrel(get_u16(&mut body)?),
        PUBCOMP => Packet::Pubcomp(get_u16(&mut body)?),
        SUBACK => {
            let packet_id = get_u16(&mut body)?;
            let properties = get_variable(&mut body)?;
            get_slice(&mut body, properties)?;
            Packet::Suback(packet_id, get_u8(&mut body)?)
        }
        PINGRESP => Packet::Pingresp,
        _ => Packet::Other,
    })
}

/// None when there is not even a reason code, which stands for success.
fn read_answer(mut body: Bytes) -> Result<Option<Answer>, Malformed> {
    let Ok(code) = get_u8(&mut body) else { return Ok(None) };
    let mut answer = Answer { code, ..Answer::default() };
    if body.is_empty() {
        return Ok(Some(answer));
    }
    let size = get_variable(&mut body)?;
    let mut properties = get_slice(&mut body, size)?;
    while let Ok(property) = get_u8(&mut properties) {
        match property {
            SERVER_KEEP_ALIVE => answer.server_keep_alive = Some(get_u16(&mut properties)?),
            RECEIVE_MAXIMUM => answer.receive_maximum = Some(get_u16(&mut properties)?),
            MAXIMUM_QOS => answer.maximum_qos = Some(get_u8(&mut properties)?),
            REASON_STRING => answer.reason = Some(get_text(&mut properties)?),
            USER_PROPERTY => {
                let name = get_text(&mut properties)?;
                answer.user_properties.push((name, get_text(&mut properties)?));
            }
            0x01 | 0x17 | 0x19 | 0x25 | 0x28..=0x2A => drop(get_slice(&mut properties, 1)?),
            0x22 | 0x23 => drop(get_slice(&mut properties, 2)?),
            0x02 | 0x11 | 0x18 | 0x27 => drop(get_slice(&mut properties, 4)?),
            0x0B => drop(get_variable(&mut properties)?),
            0x03 | 0x08 | 0x09 | 0x12 | 0x15 | 0x16 | 0x1A | 0x1C => drop(get_binary(&mut properties)?),
            _ => return Err(Malformed),
        }
    }
    Ok(Some(answer))
}

fn get_u8(data: &mut Bytes) -> Result<u8, Malformed> {
    data.try_get_u8().map_err(|_| Malformed)
}

fn get_u16(data: &mut Bytes) -> Result<u16, Malformed> {
    data.try_get_u16().map_err(|_| Malformed)
}

fn get_slice(data: &mut Bytes, size: usize) -> Result<Bytes, Malformed> {
    if size > data.len() { Err(Malformed) } else { Ok(data.split_to(size)) }
}

fn get_binary(data: &mut Bytes) -> Result<Bytes, Malformed> {
    let size = get_u16(data)?;
    get_slice(data, size.into())
}

fn get_text(data: &mut Bytes) -> Result<String, Malformed> {
    get_binary(data).map(|text| String::from_utf8_lossy(&text).into_owned())
}

/// A number of one to four bytes.
fn get_variable(data: &mut impl Buf) -> Result<usize, Malformed> {
    let mut value = 0;
    for shift in [0, 7, 14, 21] {
        let byte = data.try_get_u8().map_err(|_| Malformed)?;
        value |= usize::from(byte & 127) << shift;
        if byte < 128 {
            return Ok(value);
        }
    }
    Err(Malformed)
}
