// Player subtitles: WebVTT parsing (timestamps, blocks, settings, safe payload AST) and the cue
// index the overlay queries every frame.
import test from 'node:test';
import assert from 'node:assert/strict';
import {
  parseTimestamp, parseSettings, parsePayload, payloadText, parseVtt, createCueIndex, cueSetKey,
} from '../../renderer/js/player/vtt.js';

test('timestamps: hours optional, comma or dot, malformed → null', () => {
  assert.equal(parseTimestamp('01:02:03.500'), 3723.5);
  assert.equal(parseTimestamp('02:03.5'), 123.5);
  assert.equal(parseTimestamp('02:03,250'), 123.25);
  assert.equal(parseTimestamp('100:00:00.000'), 360000);
  assert.equal(parseTimestamp('1:2:3.000'), null);
  assert.equal(parseTimestamp('00:61.000'), null);
  assert.equal(parseTimestamp('abc'), null);
});

test('cue settings map to a placement snap', () => {
  assert.deepEqual(parseSettings(''), { line: null, position: null, align: 'center', size: 100, snap: 'bottom' });
  assert.equal(parseSettings('line:0').snap, 'top');
  assert.equal(parseSettings('line:2').snap, 'top');
  assert.equal(parseSettings('line:-1').snap, 'bottom');
  assert.equal(parseSettings('line:10%').snap, 'top');
  assert.equal(parseSettings('line:50%').snap, 'middle');
  assert.equal(parseSettings('line:90%,end').snap, 'bottom');
  assert.equal(parseSettings('align:left').align, 'start');
  assert.equal(parseSettings('align:right').align, 'end');
  assert.equal(parseSettings('align:middle').align, 'center');
  assert.equal(parseSettings('align:bogus').align, 'center');
  const settings = parseSettings('position:20%,line-left size:50%');
  assert.equal(settings.position, 20);
  assert.equal(settings.size, 50);
});

test('payload AST: nested tags, classes, voices, entities; unknown tags and markup never survive', () => {
  const nodes = parsePayload('<i>Hello <b>there</b></i>\n<c.yellow.big>x</c> <v Bob Smith>Hi');
  assert.equal(nodes[0].type, 'i');
  assert.equal(nodes[0].children[1].type, 'b');
  assert.equal(nodes[1].type, 'br');
  assert.deepEqual(nodes[2].classes, ['yellow', 'big']);
  assert.equal(nodes[4].type, 'v');
  assert.equal(nodes[4].annotation, 'Bob Smith');
  assert.equal(payloadText(nodes), 'Hello there\nx Hi');

  const hostile = parsePayload('<script>alert(1)</script><img src=x onerror=alert(2)>&lt;b&gt;bold&lt;/b&gt;');
  assert.ok(hostile.every((node) => node.type === 'text'), 'unknown tags are dropped');
  assert.equal(payloadText(hostile), 'alert(1)<b>bold</b>');

  const karaoke = parsePayload('one <00:00:01.000>two');
  assert.equal(payloadText(karaoke), 'one two');
  assert.equal(payloadText(parsePayload('caf&eacute; &amp; &#x263A; &#9731; &nbsp;')), 'caf&eacute; & ☺ ☃ \u00A0', 'unknown named references stay literal; &nbsp; is U+00A0');
  assert.equal(payloadText(parsePayload('<ruby>漢<rt>kan</rt></ruby>')), '漢', 'ruby text is not part of the plain text');
});

test('document: header, NOTE/STYLE blocks, ids, CRLF, BOM, malformed blocks skipped, sorted', () => {
  const source = '﻿WEBVTT - title\r\nKind: captions\r\n\r\n'
    + 'NOTE a comment\r\n\r\n'
    + 'STYLE\r\n::cue { color: red }\r\n\r\n'
    + 'cue-2\r\n00:00:05.000 --> 00:00:07.000 line:0\r\nSecond <i>cue</i>\r\n\r\n'
    + '00:00:01.000 --> 00:00:03.000\r\nFirst\r\ntwo lines\r\n\r\n'
    + '00:00:09.000 --> 00:00:08.000\r\nends before it starts\r\n\r\n'
    + 'garbage block without timing\r\n\r\n'
    + '00:00:04.000 --> 00:00:04.500\r\n\r\n';
  const cues = parseVtt(source);
  assert.equal(cues.length, 2);
  assert.equal(cues[0].text, 'First\ntwo lines');
  assert.equal(cues[0].id, null);
  assert.equal(cues[1].id, 'cue-2');
  assert.equal(cues[1].start, 5);
  assert.equal(cues[1].end, 7);
  assert.equal(cues[1].settings.snap, 'top');
  assert.equal(cues[1].text, 'Second cue');
  assert.deepEqual(parseVtt(''), []);
  assert.deepEqual(parseVtt(null), []);
});

test('cue index: start inclusive, end exclusive, overlaps in document order, long cues found', () => {
  const cues = parseVtt([
    'WEBVTT', '',
    '00:00:00.000 --> 00:01:40.000', 'Long sign', '',
    '00:00:10.000 --> 00:00:12.000', 'A', '',
    '00:00:11.000 --> 00:00:13.000', 'B', '',
    '00:00:20.000 --> 00:00:21.000', 'C', '',
  ].join('\n'));
  const index = createCueIndex(cues);
  assert.equal(index.size, 4);
  const texts = (t) => index.at(t).map((cue) => cue.text);
  assert.deepEqual(texts(5), ['Long sign']);
  assert.deepEqual(texts(10), ['Long sign', 'A']);
  assert.deepEqual(texts(11.5), ['Long sign', 'A', 'B']);
  assert.deepEqual(texts(12), ['Long sign', 'B']);
  assert.deepEqual(texts(20.999), ['Long sign', 'C']);
  assert.deepEqual(texts(100), []);
  assert.deepEqual(texts(Number.NaN), []);
  assert.equal(cueSetKey(index.at(11.5)), '0,1,2');
  assert.equal(cueSetKey([]), '');
  assert.deepEqual(createCueIndex([]).at(3), []);
});
