import 'dart:async';
import 'dart:convert';

import 'package:avelri_gestao/app/theme/branding_controller.dart';
import 'package:avelri_gestao/app/theme/branding_repository.dart';
import 'package:avelri_gestao/app/theme/gym_branding.dart';
import 'package:avelri_gestao/core/network/api_client.dart';
import 'package:avelri_gestao/features/students/data/students_service.dart';
import 'package:avelri_gestao/features/students/presentation/student_access_recovery_action.dart';
import 'package:avelri_gestao/features/students/presentation/student_details_page.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:provider/provider.dart';

import '../../support/management_test_scope.dart';

const _token =
    'AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA';

void main() {
  testWidgets('Admin confirms recipient and shares the real recovery link', (
    tester,
  ) async {
    String? copied;
    final messenger =
        TestDefaultBinaryMessengerBinding.instance.defaultBinaryMessenger;
    messenger.setMockMethodCallHandler(SystemChannels.platform, (call) async {
      if (call.method == 'Clipboard.setData') {
        copied = (call.arguments as Map<Object?, Object?>)['text'] as String?;
      }
      return null;
    });
    addTearDown(() =>
        messenger.setMockMethodCallHandler(SystemChannels.platform, null));
    final requests = <http.Request>[];
    final opened = <Uri>[];
    final api = ApiClient(
      baseUrl: 'https://api.example.test/',
      client: MockClient((request) async {
        requests.add(request);
        return http.Response(
          jsonEncode({'token': _token, 'expiresAt': '2030-01-02T03:04:05Z'}),
          200,
        );
      }),
    );
    addTearDown(api.close);
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: StudentAccessRecoveryAction(
            studentId: 'student-1',
            studentName: 'Aluno sintético',
            studentEmail: 'aluno@example.test',
            studentsService: StudentsService(api),
            baseUrl: 'https://student.example.test',
            launchRecoveryUrl: (uri) async {
              opened.add(uri);
              return true;
            },
          ),
        ),
      ),
    );
    await tester.tap(find.text('Recuperar acesso'));
    await tester.pumpAndSettle();
    expect(find.textContaining('Aluno sintético'), findsOneWidget);
    expect(find.textContaining('invalida os links'), findsOneWidget);
    expect(
      tester
          .widget<FilledButton>(
            find.widgetWithText(FilledButton, 'Emitir link'),
          )
          .onPressed,
      isNull,
    );
    expect(requests, isEmpty);
    await tester.tap(find.byType(CheckboxListTile));
    await tester.pump();
    await tester.tap(find.text('Emitir link'));
    await tester.pump(const Duration(milliseconds: 400));
    expect(requests, hasLength(1));
    expect(requests.single.method, 'POST');
    expect(requests.single.url.path, '/api/students/student-1/access-recovery');
    expect(jsonDecode(requests.single.body), isEmpty);
    expect(find.textContaining('Válido até'), findsOneWidget);
    expect(find.text('Abrir WhatsApp'), findsOneWidget);
    expect(find.text('Abrir e-mail'), findsOneWidget);
    expect(find.text('Copiar link'), findsOneWidget);
    expect(find.text('Copiar mensagem'), findsOneWidget);
    expect(find.textContaining('senha do aluno'), findsNothing);

    await tester.tap(find.text('Copiar link'));
    await tester.pumpAndSettle();
    expect(
      copied,
      'https://student.example.test/recuperar-acesso?token=$_token',
    );

    await tester.tap(find.text('Recuperar acesso'));
    await tester.pumpAndSettle();
    await tester.tap(find.byType(CheckboxListTile));
    await tester.pump();
    await tester.tap(find.text('Emitir link'));
    await tester.pump(const Duration(milliseconds: 400));
    await tester.tap(find.text('Abrir WhatsApp'));
    await tester.pumpAndSettle();
    expect(opened.single.host, 'wa.me');
    expect(opened.single.queryParameters['text'], contains(_token));
  });

  testWidgets('prevents simultaneous issuance while the API is pending', (
    tester,
  ) async {
    final pending = Completer<http.Response>();
    var requests = 0;
    final api = ApiClient(
      baseUrl: 'https://api.example.test/',
      client: MockClient((_) {
        requests++;
        return pending.future;
      }),
    );
    addTearDown(api.close);
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: StudentAccessRecoveryAction(
            studentId: 'student-1',
            studentName: 'Aluno sintético',
            studentEmail: 'aluno@example.test',
            studentsService: StudentsService(api),
            baseUrl: 'https://student.example.test',
          ),
        ),
      ),
    );
    await tester.tap(find.text('Recuperar acesso'));
    await tester.pumpAndSettle();
    await tester.tap(find.byType(CheckboxListTile));
    await tester.pump();
    await tester.tap(find.text('Emitir link'));
    await tester.pump();
    expect(requests, 1);
    expect(find.text('Emitindo…'), findsOneWidget);
    pending.complete(
      http.Response(
        jsonEncode({'token': _token, 'expiresAt': '2030-01-02T03:04:05Z'}),
        200,
      ),
    );
    await tester.pump(const Duration(milliseconds: 400));
    expect(requests, 1);
  });

  testWidgets('shows recovery only for eligible linked students', (
    tester,
  ) async {
    final api = ApiClient(
      baseUrl: 'https://api.example.test/',
      client: MockClient((request) async {
        if (request.url.path == '/api/students/student-1') {
          return http.Response(
            jsonEncode({
              'id': 'student-1',
              'name': 'Aluno sintético',
              'email': 'aluno@example.test',
              'phone': null,
              'birthDate': null,
              'isActive': true,
              'createdAt': '2026-01-01T00:00:00Z',
              'enrollmentStatus': null,
              'planName': null,
              'enrollmentEndDate': null,
              'archivedAt': null,
              'appAccessEnabled': true,
              'userId': 'user-1',
            }),
            200,
          );
        }
        if (request.url.path.endsWith('/financial-history') ||
            request.url.path.contains('/credentials/')) {
          return http.Response('[]', 200);
        }
        return http.Response('{}', 404);
      }),
    );
    addTearDown(api.close);
    final branding = BrandingController(
      _BrandingRepository(),
      defaultBranding: const GymBranding(
        id: 'test',
        displayName: 'Avelri Test',
        primaryColor: Colors.blue,
        secondaryColor: Colors.lightBlue,
        backgroundColor: Colors.white,
        brightness: Brightness.light,
      ),
    );
    await tester.pumpWidget(
      ManagementTestScope(
        api: api,
        erpEnabled: false,
        child: ChangeNotifierProvider<BrandingController>.value(
          value: branding,
          child: const MaterialApp(
            home: Scaffold(body: StudentDetailsPage(studentId: 'student-1')),
          ),
        ),
      ),
    );
    await tester.pumpAndSettle();
    expect(find.text('Recuperar acesso'), findsOneWidget);
    expect(find.text('Desabilitar acesso'), findsOneWidget);
    expect(find.text('Reemitir convite'), findsNothing);
  });
}

class _BrandingRepository implements BrandingRepository {
  @override
  Future<GymBranding?> getByGymId(String gymId) async => null;
}
