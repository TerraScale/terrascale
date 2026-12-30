import 'dart:convert';
import 'dart:io';

import 'package:terrascale/terrascale.dart';
import 'package:test/test.dart';

const _version = '2026-12-30T11:00:00.1234567Z';
const _searchPath = '/databases/main/collections/things/search';

final class _Stub {
  _Stub(this.client, this.sent);

  final TerraScaleClient client;
  final List<String> sent;

  DatabaseClient get db => client.db('main');
}

Future<_Stub> _stub(String answer, {int status = 200}) async {
  final sent = <String>[];
  final server = await HttpServer.bind(InternetAddress.loopbackIPv4, 0);
  server.listen((request) async {
    final body = await utf8.decoder.bind(request).join();
    sent.add('${request.method} ${request.uri} $body'.trim());
    request.response
      ..statusCode = status
      ..headers.contentType = ContentType.json
      ..write(answer);
    await request.response.close();
  });
  final client = TerraScaleClient(url: 'http://127.0.0.1:${server.port}', token: 'secret');
  addTearDown(() async {
    client.close();
    await server.close(force: true);
  });
  return _Stub(client, sent);
}

final _refused = throwsA(isA<TerraScaleError>()
    .having((error) => error.kind, 'kind', TerraScaleErrorKind.invalid)
    .having((error) => error.code, 'code', 'validation_error'));

void main() {
  test('a check and the conditions go out as they are and the results are read', () async {
    final stub = await _stub('{"results":[{"op":"Check","collection":"rules","id":"tax","document":null},'
        '{"op":"Update","collection":"orders","id":"o1","updatedAt":"$_version"},'
        '{"op":"Delete","collection":"orders","id":"o2","missing":true}]}');
    final answer = await stub.db.transaction(
      [
        TransactionOperation.check(collection: 'rules', id: 'tax', ifUpdatedAt: _version),
        const TransactionOperation(
          op: TransactionOpKind.update,
          collection: 'orders',
          id: 'o1',
          data: {'n': 1},
          ifUpdatedAt: _version,
        ),
        const TransactionOperation(op: TransactionOpKind.delete, collection: 'orders', id: 'o2', ifExists: true),
      ],
      returnDocuments: false,
    );
    expect(stub.sent.single, 'POST /databases/main/transactions '
        '{"operations":[{"op":"Check","collection":"rules","id":"tax","ifUpdatedAt":"$_version"},'
        '{"op":"Update","collection":"orders","id":"o1","data":{"n":1},"ifUpdatedAt":"$_version"},'
        '{"op":"Delete","collection":"orders","id":"o2","ifExists":true}],"returnDocuments":false}');
    expect(answer.results[0].op, 'Check');
    expect(answer.results[0].document, isNull);
    expect(answer.results[0].updatedAt, isNull);
    expect(answer.results[1].updatedAt, _version);
    expect(answer.results[2].missing, isTrue);
  });

  test('a changed document names the operation that failed', () async {
    final stub = await _stub(
      '{"code":"precondition_failed","message":"m","operation":{"index":1,"collection":"rules","id":"tax"}}',
      status: 412,
    );
    await expectLater(
      stub.db.transaction([TransactionOperation.check(collection: 'rules', id: 'tax', ifUpdatedAt: _version)]),
      throwsA(isA<TerraScaleError>()
          .having((error) => error.isPreconditionFailed, 'isPreconditionFailed', true)
          .having((error) => error.operation?.index, 'index', 1)
          .having((error) => error.operation?.collection, 'collection', 'rules')
          .having((error) => error.operation?.id, 'id', 'tax')),
    );
  });

  test('documents are sent as the JSON encoder writes them', () async {
    final stub = await _stub('{"id":"a","createdAt":"t","updatedAt":"t","data":{}}');
    final things = stub.db.collection('things');
    final data = <String, Object?>{
      'text': 'é "q" \\ \n \u0001 \u{1F600} \uD800',
      'numbers': [1, -2.5, 1e21, 9007199254740993],
      'nested': {'a': <Object?>[], 'b': null, 'c': true},
    };
    await things.insert(data);
    expect(stub.sent.single, 'POST /databases/main/collections/things/documents ${jsonEncode(data)}');
    await expectLater(
      things.insert({'n': double.nan}),
      throwsA(isA<TerraScaleError>().having((error) => error.code, 'code', 'invalid_document')),
    );
    expect(stub.sent, hasLength(1));
  });

  test('a check without an id or a version is refused before it is sent', () async {
    final stub = await _stub('{"results":[]}');
    expect(() => TransactionOperation.check(collection: 'rules', id: '', ifUpdatedAt: _version), _refused);
    expect(() => TransactionOperation.check(collection: 'rules', id: 'tax', ifUpdatedAt: ''), _refused);
    const incomplete = TransactionOperation(op: TransactionOpKind.check, collection: 'rules', id: 'tax');
    await expectLater(stub.db.transaction([incomplete]), _refused);
    expect(stub.sent, isEmpty);
  });

  test('a search uses the canonical GET, or a POST for a vector', () async {
    final stub = await _stub('{"items":[{"id":"a","createdAt":"t","updatedAt":"t","data":{"n":1},"score":2.5},'
        '{"id":"b","createdAt":"t","updatedAt":"t","data":{}}],"total":2,"limit":20,"offset":0}');
    final things = stub.db.collection('things');
    final answer = await things.search(
      'casa nova',
      options: SearchOptions(
        where: Filter.eq('n', 1),
        include: [IncludeSpec(relation: 'owner')],
        select: const ['n', 'm'],
        limit: 5,
        offset: 2,
        includeTotal: false,
        match: SearchMatch.any,
        languages: const [SearchLanguage.pt, SearchLanguage.en],
        scores: true,
      ),
    );
    expect(answer.items.map((item) => item.score), [2.5, null]);
    await things.search(
      'casa',
      options: const SearchOptions(limit: 20, offset: 0, includeTotal: true, match: SearchMatch.all, scores: false),
    );
    await things.search(
      'casa',
      options: SearchOptions(
        match: SearchMatch.any,
        languages: const [SearchLanguage.pt],
        scores: true,
        vector: SearchVector(field: 'embedding', vector: const [1, 0.5]),
      ),
    );
    expect(stub.sent, [
      'GET $_searchPath?include=owner&includeTotal=false&languages=pt%2Cen&limit=5&match=any&offset=2&q=casa%20nova'
          '&scores=true&select=n%2Cm&where=%7B%22field%22%3A%22n%22%2C%22op%22%3A%22Eq%22%2C%22value%22%3A1%7D',
      'GET $_searchPath?q=casa',
      'POST $_searchPath {"query":"casa","match":"any","languages":["pt"],"scores":true,'
          '"vector":{"field":"embedding","vector":[1,0.5]}}',
    ]);
  });

  test('searchIds returns ids with scores and accepts up to 1000', () async {
    final stub = await _stub('{"items":[{"id":"a","score":1.25}],"total":1,"limit":1000,"offset":0}');
    final answer = await stub.db.collection('things').searchIds('casa', options: const SearchOptions(limit: 1000));
    expect((answer.items.single.id, answer.items.single.score, answer.total, answer.limit), ('a', 1.25, 1, 1000));
    expect(stub.sent.single, 'GET $_searchPath?idsOnly=true&limit=1000&q=casa');
  });

  test('a wrong search is refused before it is sent', () async {
    final stub = await _stub('{}');
    final things = stub.db.collection('things');
    await expectLater(things.search(' '), _refused);
    await expectLater(things.search('a', options: const SearchOptions(limit: 201)), _refused);
    await expectLater(things.search('a', options: const SearchOptions(offset: -1)), _refused);
    final notFinite = SearchVector(field: 'v', vector: const [double.nan]);
    await expectLater(things.search('a', options: SearchOptions(vector: notFinite)), _refused);
    await expectLater(things.searchIds('a', options: const SearchOptions(limit: 1001)), _refused);
    await expectLater(things.searchIds('a', options: const SearchOptions(select: ['n'])), _refused);
    await expectLater(things.searchIds('a', options: SearchOptions(include: [IncludeSpec(relation: 'owner')])), _refused);
    expect(stub.sent, isEmpty);
  });
}
