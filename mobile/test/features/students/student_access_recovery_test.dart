import 'dart:async';
import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:gymflow/core/network/api_client.dart';
import 'package:gymflow/features/students/data/students_service.dart';
import 'package:gymflow/features/students/models/student_summary.dart';
import 'package:gymflow/features/students/presentation/student_access_recovery_action.dart';
import 'package:gymflow/features/students/presentation/student_app_access_section.dart';
import 'package:gymflow/features/students/presentation/student_details_view_model.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';
import 'package:provider/provider.dart';

const _token =
    'BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB';

StudentSummary _student({
  bool active = true,
  bool enabled = true,
  String? userId = 'user-1',
  DateTime? archivedAt,
}) => StudentSummary(
  id: 'student-1',
  name: 'Aluno sintético',
  email: 'aluno@example.test',
  phone: null,
  birthDate: null,
  isActive: active,
  createdAt: DateTime.utc(2026),
  archivedAt: archivedAt,
  appAccessEnabled: enabled,
  userId: userId,
);

void main() {
  testWidgets(
    'requires recipient confirmation and shares the API recovery link',
    (tester) async {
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
      expect(
        requests.single.url.path,
        '/api/students/student-1/access-recovery',
      );
      expect(requests.single.method, 'POST');
      expect(jsonDecode(requests.single.body), isEmpty);
      expect(find.textContaining('Válido até'), findsOneWidget);
      expect(find.text('Abrir e-mail'), findsOneWidget);
      expect(find.text('Abrir WhatsApp'), findsOneWidget);
      expect(find.text('Copiar mensagem'), findsOneWidget);
      expect(find.text('Copiar link'), findsOneWidget);
      await tester.tap(find.text('Copiar mensagem'));
      await tester.pumpAndSettle();
      expect(copied, contains('recuperar-acesso?token=$_token'));
      expect(copied, isNot(contains('senha temporária')));

      await tester.tap(find.text('Recuperar acesso'));
      await tester.pumpAndSettle();
      await tester.tap(find.byType(CheckboxListTile));
      await tester.pump();
      await tester.tap(find.text('Emitir link'));
    await tester.pump(const Duration(milliseconds: 400));
      await tester.tap(find.text('Abrir e-mail'));
      await tester.pumpAndSettle();
      expect(opened.single.scheme, 'mailto');
      expect(opened.single.path, 'aluno@example.test');
      expect(opened.single.queryParameters['body'], contains(_token));
    },
  );

  testWidgets('keeps recovery, reissue and disabling in their correct states', (
    tester,
  ) async {
    final posts = <Map<String, dynamic>>[];
    final api = ApiClient(
      baseUrl: 'https://api.example.test/',
      client: MockClient((request) async {
        if (request.method == 'GET') {
          return http.Response(
            jsonEncode({
              'id': 'student-1',
              'name': 'Aluno sintético',
              'email': 'aluno@example.test',
              'phone': null,
              'birthDate': null,
              'isActive': true,
              'createdAt': '2026-01-01T00:00:00Z',
              'archivedAt': null,
              'appAccessEnabled': true,
              'userId': 'user-1',
            }),
            200,
          );
        }
        posts.add(jsonDecode(request.body) as Map<String, dynamic>);
        return http.Response(
          '{"enabled":false,"token":null,"expiresAt":null}',
          200,
        );
      }),
    );
    addTearDown(api.close);
    final viewModel = StudentDetailsViewModel(
      StudentsService(api),
      'student-1',
    );
    addTearDown(viewModel.dispose);
    await viewModel.load();

    Future<void> show(StudentSummary student) async {
      await tester.pumpWidget(
        MultiProvider(
          providers: [
            Provider<ApiClient>.value(value: api),
            ChangeNotifierProvider<StudentDetailsViewModel>.value(
              value: viewModel,
            ),
          ],
          child: MaterialApp(
            home: Scaffold(body: StudentAppAccessSection(student: student)),
          ),
        ),
      );
      await tester.pumpAndSettle();
    }

    await show(_student());
    expect(find.text('Recuperar acesso'), findsOneWidget);
    expect(find.text('Desabilitar acesso'), findsOneWidget);
    expect(find.text('Reemitir convite'), findsNothing);

    await tester.tap(find.text('Desabilitar acesso'));
    await tester.pumpAndSettle();
    await tester.tap(find.widgetWithText(FilledButton, 'Desabilitar acesso'));
    await tester.pumpAndSettle();
    expect(posts.single, {'enabled': false});

    await show(_student(userId: null));
    expect(find.text('Reemitir convite'), findsOneWidget);
    expect(find.text('Recuperar acesso'), findsNothing);
    await show(_student(active: false));
    expect(find.text('Recuperar acesso'), findsNothing);
    await show(_student(archivedAt: DateTime.utc(2026)));
    expect(find.text('Recuperar acesso'), findsNothing);
    await show(_student(enabled: false));
    expect(find.text('Recuperar acesso'), findsNothing);
  });

  testWidgets('blocks another issue while the request is pending', (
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
}
