use crate::sse::{ServerSentEvent, SseParser};

fn feed(chunks: &[&[u8]]) -> Vec<ServerSentEvent> {
    let mut parser = SseParser::with_limit(crate::realtime::DEFAULT_MAX_EVENT_BYTES);
    let mut events = Vec::new();
    for chunk in chunks {
        parser.push(chunk, &mut events);
    }
    parser.flush(&mut events);
    events
}

#[test]
fn parses_basic_event_with_default_name() {
    let events = feed(&[b"data: hello\n\n"]);
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].event, "message");
    assert_eq!(events[0].data, "hello");
}

#[test]
fn strips_bom_split_across_chunks() {
    let events = feed(&[b"\xEF", b"\xBB", b"\xBFdata: x\n\n"]);
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].data, "x");
}

#[test]
fn bom_only_stripped_once() {
    let events = feed(&[b"\xEF\xBB\xBFdata: a\n\n\xEF\xBB\xBFdata: b\n\n"]);
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].data, "a");
}

#[test]
fn crlf_split_across_chunks_is_single_line_break() {
    let events = feed(&[b"event: live\r", b"\ndata: 1\r", b"\n\r", b"\n"]);
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].event, "live");
    assert_eq!(events[0].data, "1");
}

#[test]
fn bare_cr_terminates_lines() {
    let events = feed(&[b"data: a\rdata: b\r\r"]);
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].data, "a\nb");
}

#[test]
fn id_with_nul_is_ignored() {
    let events = feed(&[b"id: ok\ndata: 1\n\nid: bad\0id\ndata: 2\n\n"]);
    assert_eq!(events[0].id.as_deref(), Some("ok"));
    assert_eq!(events[1].id.as_deref(), Some("ok"));
}

#[test]
fn retry_requires_digits_persists_and_comments_are_skipped() {
    let events = feed(&[b": ping\nretry: 250\ndata: x\n\nretry: 1x\ndata: y\n\n"]);
    assert_eq!(events[0].retry, Some(250));
    assert_eq!(events[1].retry, Some(250));
}

#[test]
fn empty_event_name_falls_back_to_message_and_no_data_skips_dispatch() {
    let events = feed(&[b"event:\ndata: z\n\nevent: x\n\n"]);
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].event, "message");
}

#[test]
fn byte_by_byte_fuzz_matches_whole_input() {
    let input: &[u8] = b"\xEF\xBB\xBFid: 7\r\nevent: live\r\ndata: {\"a\":1}\r\ndata: two\r\n\r\nevent: error\ndata: e\n\n";
    let whole = feed(&[input]);
    let chunks: Vec<&[u8]> = input.chunks(1).collect();
    assert_eq!(feed(&chunks), whole);
    for size in 2..7 {
        let chunks: Vec<&[u8]> = input.chunks(size).collect();
        assert_eq!(feed(&chunks), whole);
    }
    assert_eq!(whole.len(), 2);
    assert_eq!(whole[0].data, "{\"a\":1}\ntwo");
}

#[test]
fn swar_line_scan_matches_naive() {
    let mut seed = 0x9E37_79B9_7F4A_7C15u64;
    for length in 0..80 {
        for _ in 0..40 {
            let bytes: Vec<u8> = (0..length)
                .map(|_| {
                    seed ^= seed << 13;
                    seed ^= seed >> 7;
                    seed ^= seed << 17;
                    [b'a', b'\n', b'\r', 0x8A, 0x0D ^ 0x80, 0x00, 0xFF, b'z'][(seed % 8) as usize]
                })
                .collect();
            let naive = bytes.iter().position(|&b| b == b'\n' || b == b'\r');
            assert_eq!(crate::sse::find_eol(&bytes), naive, "{bytes:?}");
        }
    }
}

#[test]
fn long_lines_in_many_chunks_match_whole_input_with_a_split_crlf() {
    let mut input = b"event: live\ndata: ".to_vec();
    input.extend(std::iter::repeat_n(b'x', 200_000));
    input.extend_from_slice(b"\r\ndata: y\r\n\r\n");
    let whole = feed(&[&input]);
    assert_eq!((whole.len(), whole[0].data.len()), (1, 200_002));
    let split = input.iter().position(|&b| b == b'\r').unwrap_or_default() + 1;
    let (head, tail) = input.split_at(split);
    let mut chunks: Vec<&[u8]> = head.chunks(4096).collect();
    chunks.extend(tail.chunks(3));
    assert_eq!(feed(&chunks), whole);
}

#[test]
fn overflow_stops_scanning_immediately_and_ignores_flush() {
    let mut parser = SseParser::with_limit(8);
    let mut events = Vec::new();
    parser.push(b"data: ok\n\ndata: 123456789\nid: 99\nretry: 500\ntrailing", &mut events);
    assert!(parser.overflowed());
    assert_eq!(events.len(), 1);
    assert_eq!(events[0].data, "ok");
    parser.flush(&mut events);
    assert_eq!(events.len(), 1);
}
