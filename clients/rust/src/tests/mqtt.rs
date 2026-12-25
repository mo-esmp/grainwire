use bytes::{Bytes, BytesMut};

use crate::mqtt::{self, Answer, Malformed, Packet, PacketReader};

const ANY_SIZE: usize = usize::MAX;

fn written(write: impl FnOnce(&mut BytesMut)) -> Vec<u8> {
    let mut out = BytesMut::new();
    write(&mut out);
    out.to_vec()
}

fn read(data: &[u8]) -> Result<Vec<Packet>, Malformed> {
    let mut reader = PacketReader::new(ANY_SIZE);
    reader.add(Bytes::copy_from_slice(data));
    let mut packets = Vec::new();
    while let Some(packet) = reader.next()? {
        packets.push(packet);
    }
    Ok(packets)
}

#[test]
fn the_packets_are_written_as_mqtt_says() {
    assert_eq!(
        written(|out| mqtt::put_connect(out, "c1", "token", None, 60, 4096)),
        b"\x10\x1b\x00\x04MQTT\x05\x82\x00\x3c\x05\x27\x00\x00\x10\x00\x00\x02c1\x00\x05token"
    );
    assert_eq!(
        written(|out| mqtt::put_connect(out, "c1", "u", Some("p"), 258, 1)),
        b"\x10\x1a\x00\x04MQTT\x05\xc2\x01\x02\x05\x27\x00\x00\x00\x01\x00\x02c1\x00\x01u\x00\x01p"
    );
    assert_eq!(written(|out| mqtt::put_subscribe(out, 258, "a/b", 2)), b"\x82\x09\x01\x02\x00\x00\x03a/b\x02");
    assert_eq!(written(|out| mqtt::put_publish(out, "a", b"hi", 1, 3)), b"\x32\x08\x00\x01a\x00\x03\x00hi");
    assert_eq!(written(|out| mqtt::put_publish(out, "a", b"", 2, 3)), b"\x34\x06\x00\x01a\x00\x03\x00");
    assert_eq!(written(|out| mqtt::put_puback(out, 1)), b"\x40\x02\x00\x01");
    assert_eq!(written(|out| mqtt::put_pubrec(out, 1)), b"\x50\x02\x00\x01");
    assert_eq!(written(|out| mqtt::put_pubrel(out, 1)), b"\x62\x02\x00\x01");
    assert_eq!(written(|out| mqtt::put_pubcomp(out, 1)), b"\x70\x02\x00\x01");
    assert_eq!(written(mqtt::put_pingreq), b"\xc0\x00");
    assert_eq!(written(mqtt::put_disconnect), b"\xe0\x00");
}

#[test]
fn the_length_of_a_packet_takes_one_to_four_bytes() {
    for (payload, header) in [
        (120, &[0x32, 0x7E][..]),
        (121, &[0x32, 0x7F]),
        (122, &[0x32, 0x80, 0x01]),
        (16_377, &[0x32, 0xFF, 0x7F]),
        (16_378, &[0x32, 0x80, 0x80, 0x01]),
        (2_097_146, &[0x32, 0x80, 0x80, 0x80, 0x01]),
    ] {
        let packet = written(|out| mqtt::put_publish(out, "a", &vec![7; payload], 1, 1));
        assert_eq!(&packet[..header.len()], header, "{payload}");
        let packets = read(&packet).unwrap();
        let [Packet::Publish { qos: 1, packet_id: 1, payload: read }] = &packets[..] else {
            panic!("{payload}: {} packets", packets.len())
        };
        assert_eq!(read.len(), payload);
    }
    assert_eq!(mqtt::max_payload("a") + 6, 0x0FFF_FFFF);
}

#[test]
fn packets_are_read_however_they_are_cut() {
    let data = b"\x20\x03\x00\x00\x00\x90\x04\x00\x01\x00\x02\x30\x06\x00\x01a\x00hi\x32\x07\x00\x01a\x00\x05\x00x\
        \x40\x02\x00\x01\x50\x03\x00\x02\x87\x62\x02\x00\x03\x70\x03\x00\x04\x00\xd0\x00\xf0\x00\xe0\x01\x8b";
    let whole = read(data).unwrap();
    assert_eq!(
        whole,
        [
            Packet::Connack(Answer::default()),
            Packet::Suback(1, 2),
            Packet::Publish { qos: 0, packet_id: 0, payload: Bytes::from_static(b"hi") },
            Packet::Publish { qos: 1, packet_id: 5, payload: Bytes::from_static(b"x") },
            Packet::Puback(1),
            Packet::Pubrec(2, 0x87),
            Packet::Pubrel(3),
            Packet::Pubcomp(4),
            Packet::Pingresp,
            Packet::Other,
            Packet::Disconnect(Answer { code: 0x8B, ..Answer::default() }),
        ]
    );
    for size in 1..data.len() {
        let mut reader = PacketReader::new(ANY_SIZE);
        let mut packets = Vec::new();
        for part in data.chunks(size) {
            reader.add(Bytes::copy_from_slice(part));
            while let Some(packet) = reader.next().unwrap() {
                packets.push(packet);
            }
        }
        assert_eq!(packets, whole, "parts of {size}");
    }
}

#[test]
fn c42_a_packet_larger_than_the_client_accepts_is_refused_on_its_first_bytes() {
    let packet = written(|out| mqtt::put_publish(out, "a", &[7; 300], 1, 1));
    for size in [1, 100, packet.len()] {
        let cut = |max_packet| {
            let mut reader = PacketReader::new(max_packet);
            for (count, part) in packet.chunks(size).enumerate() {
                reader.add(Bytes::copy_from_slice(part));
                match reader.next() {
                    Ok(None) => {}
                    Ok(Some(_)) => return Ok(count),
                    Err(Malformed) => return Err(count),
                }
            }
            panic!("the packet is not complete");
        };
        assert!(cut(packet.len()).is_ok(), "parts of {size}");
        // Its length is known with the third byte.
        assert_eq!(cut(packet.len() - 1), Err(2 / size), "parts of {size}");
    }
}

#[test]
fn the_properties_the_client_needs_are_found_among_all_the_others() {
    let properties = b"\x01\x01\x02\0\0\0\x01\x03\0\x01x\x08\0\x01x\x09\0\x01x\x0b\x81\x01\x11\0\0\0\x01\x12\0\x01x\
        \x13\x00\x1e\x15\0\x01x\x16\0\x01x\x17\x01\x18\0\0\0\x01\x19\x01\x1a\0\x01x\x1c\0\x01x\x1f\0\x04full\
        \x21\x00\x0a\x22\0\x01\x23\0\x01\x24\x01\x25\x01\x26\0\x01a\0\x01b\x27\0\0\0\x01\x28\x01\x29\x01\x2a\x01\
        \x26\0\x01a\0\x02\xffc";
    let body = [&[0, 0x97, u8::try_from(properties.len()).unwrap()][..], properties].concat();
    let packet = [&[0x20, u8::try_from(body.len()).unwrap()][..], &body].concat();
    let packets = read(&packet).unwrap();
    let pair = |value: &str| ("a".to_owned(), value.to_owned());
    let answer = Answer {
        code: 0x97,
        server_keep_alive: Some(30),
        receive_maximum: Some(10),
        maximum_qos: Some(1),
        reason: Some("full".to_owned()),
        user_properties: vec![pair("b"), pair("\u{fffd}c")],
    };
    assert_eq!(packets, [Packet::Connack(answer)]);
}

#[test]
fn what_is_not_mqtt_is_refused_and_never_read_beyond_its_end() {
    for data in [
        &b"\x30\xff\xff\xff\xff\x01"[..], // a length of five bytes
        b"\x20\x00",                      // a CONNACK without anything
        b"\x20\x01\x00",                  // and without a reason code
        b"\x20\x04\x00\x00\x01\x7f",      // an unknown property
        b"\x20\x03\x00\x00\x05",          // properties longer than the packet
        b"\x20\x05\x00\x00\x02\x21\x01",  // a property that is cut off
        b"\x30\x01\x00",                  // a topic that is cut off
        b"\x30\x03\x00\x05a",
        b"\x32\x03\x00\x01a",     // no packet id
        b"\x30\x04\x00\x01a\x05", // properties longer than the packet
        b"\x90\x03\x00\x01\x00",  // a SUBACK without a reason code
        b"\x40\x01\x00",          // an acknowledgement of nothing
    ] {
        assert_eq!(read(data), Err(Malformed), "{data:x?}");
    }

    // Anything else ends in one way or the other, and does not panic.
    let mut state = 1_u32;
    for _ in 0..20_000 {
        let data: Vec<u8> = (0..12)
            .map(|_| {
                state = state.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
                state.to_be_bytes()[0]
            })
            .collect();
        for first in [0x20, 0x30, 0x32, 0x50, 0x90, 0xE0] {
            let _ = read(&[&[first, 12], &data[..]].concat());
        }
    }
}

#[test]
fn a_reason_is_given_in_the_servers_words_or_in_those_of_mqtt() {
    assert_eq!(mqtt::describe(0x87, None), "not authorized (0x87)");
    assert_eq!(mqtt::describe(0x87, Some("")), "not authorized (0x87)");
    assert_eq!(mqtt::describe(0x87, Some("go away")), "go away (0x87)");
    assert_eq!(mqtt::describe(0xB1, None), "0xB1");
}
