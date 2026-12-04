import 'dart:async';
import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:go_router/go_router.dart';
import 'package:gymflow/core/network/api_client.dart';
import 'package:gymflow/core/web/activation_route_compat.dart';
import 'package:gymflow/features/auth/data/auth_service.dart';
import 'package:gymflow/features/auth/presentation/recover_access_page.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';

const _token =
    'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA';

Widget _app(AuthService service, {String token = _token}) {
  final router = GoRouter(
    initialLocation: '/recuperar-acesso',
    routes: [
      GoRoute(
        path: '/recuperar-acesso',
        builder: (_, _) =>
            RecoverAccessPage(authService: service, token: token),
      ),
      GoRoute(
        path: '/login',
        builder: (_, _) => const Scaffold(body: Text('Login de teste')),
      ),
    ],
  );
  return MaterialApp.router(routerConfig: router);
}

void main() {
  test('converts the direct recovery URL and removes only its token', () {
    final direct = Uri.parse(
      'https://avelri.pages.dev/recuperar-acesso?token=$_token&source=manual',
    );
    final hashUrl = publicTokenHashRouteForDirectUrl(direct);
    expect(
      hashUrl.toString(),
      'https://avelri.pages.dev/#/recuperar-acesso?token=$_token&source=manual',
    );
    expect(
      publicTokenHashRouteWithoutToken(hashUrl!).toString(),
      'https://avelri.pages.dev/#/recuperar-acesso?source=manual',
    );
    expect(
      publicTokenHashRouteForDirectUrl(
        Uri.parse('https://avelri.pages.dev/login'),
      ),
      isNull,
    );
  });

  testWidgets('posts to the real recovery contract and returns to login', (
    tester,
  ) async {
    final requests = <http.Request>[];
    final service = AuthService(
      ApiClient(
        baseUrl: 'https://api.example.test/',
        client: MockClient((request) async {
          requests.add(request);
          return http.Response('', 204);
        }),
      ),
    );
    await tester.pumpWidget(_app(service));
    await tester.pumpAndSettle();
    await tester.enterText(
      find.byKey(const Key('recovery-password')),
      'senha-nova-123',
    );
    await tester.enterText(
      find.byKey(const Key('recovery-confirmation')),
      'senha-nova-123',
    );
    await tester.tap(find.text('Redefinir senha'));
    await tester.pumpAndSettle();

    expect(find.text('Senha redefinida'), findsOneWidget);
    expect(requests, hasLength(1));
    expect(requests.single.url.path, '/api/students/access-recovery/redeem');
    expect(requests.single.headers.containsKey('authorization'), isFalse);
    expect(jsonDecode(requests.single.body), {
      'token': _token,
      'password': 'senha-nova-123',
    });
    await tester.tap(find.text('Ir para o login'));
    await tester.pumpAndSettle();
    expect(find.text('Login de teste'), findsOneWidget);
  });

  testWidgets('validates password policy and confirmation locally', (
    tester,
  ) async {
    var requests = 0;
    final service = AuthService(
      ApiClient(
        baseUrl: 'https://api.example.test/',
        client: MockClient((_) async {
          requests++;
          return http.Response('', 204);
        }),
      ),
    );
    await tester.pumpWidget(_app(service));
    await tester.pumpAndSettle();
    await tester.enterText(find.byKey(const Key('recovery-password')), 'short');
    await tester.enterText(
      find.byKey(const Key('recovery-confirmation')),
      'other',
    );
    await tester.tap(find.text('Redefinir senha'));
    await tester.pump();
    expect(find.textContaining('pelo menos 8'), findsOneWidget);
    expect(find.text('As senhas não coincidem.'), findsOneWidget);
    expect(requests, 0);
  });

  testWidgets('rejects malformed and expired or used links', (tester) async {
    var requests = 0;
    final service = AuthService(
      ApiClient(
        baseUrl: 'https://api.example.test/',
        client: MockClient((_) async {
          requests++;
          return http.Response('{"message":"Link inválido ou expirado."}', 400);
        }),
      ),
    );
    await tester.pumpWidget(_app(service, token: 'invalid'));
    await tester.pumpAndSettle();
    expect(find.text('Link indisponível'), findsOneWidget);
    expect(requests, 0);

    await tester.pumpWidget(_app(service));
    await tester.pumpAndSettle();
    await tester.enterText(
      find.byKey(const Key('recovery-password')),
      'senha-nova-123',
    );
    await tester.enterText(
      find.byKey(const Key('recovery-confirmation')),
      'senha-nova-123',
    );
    await tester.tap(find.text('Redefinir senha'));
    await tester.pumpAndSettle();
    expect(find.text('Link indisponível'), findsOneWidget);
    expect(
      find.textContaining('inválido, expirou ou já foi utilizado'),
      findsOneWidget,
    );
    expect(requests, 1);
  });

  testWidgets('prevents duplicate submissions while a request is pending', (
    tester,
  ) async {
    final pending = Completer<http.Response>();
    var requests = 0;
    final service = AuthService(
      ApiClient(
        baseUrl: 'https://api.example.test/',
        client: MockClient((_) {
          requests++;
          return pending.future;
        }),
      ),
    );
    await tester.pumpWidget(_app(service));
    await tester.pumpAndSettle();
    await tester.enterText(
      find.byKey(const Key('recovery-password')),
      'senha-nova-123',
    );
    await tester.enterText(
      find.byKey(const Key('recovery-confirmation')),
      'senha-nova-123',
    );
    await tester.tap(find.text('Redefinir senha'));
    await tester.pump();
    expect(requests, 1);
    expect(
      tester.widget<FilledButton>(find.byType(FilledButton)).onPressed,
      isNull,
    );
    pending.complete(http.Response('', 204));
    await tester.pumpAndSettle();
    expect(find.text('Senha redefinida'), findsOneWidget);
    expect(requests, 1);
  });
}
