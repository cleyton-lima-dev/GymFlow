import 'dart:convert';

import 'package:avelri_gestao/core/network/api_client.dart';
import 'package:avelri_gestao/features/students/data/students_service.dart';
import 'package:avelri_gestao/features/students/models/physical_access_credential.dart';
import 'package:avelri_gestao/features/students/presentation/biometric_replacement_dialog.dart';
import 'package:avelri_gestao/features/students/presentation/student_details_view_model.dart';
import 'package:avelri_gestao/features/students/presentation/student_physical_access_section.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';

Map<String, dynamic> credentialJson(String id, {bool? retired}) => {
  'id': id,
  'studentId': 'synthetic-student',
  'type': 3,
  'providerKey': 'toletus-litenet2',
  'externalIdentifier': 'synthetic-reference',
  'isActive': retired != true,
  'createdAt': '2026-12-08T00:00:00Z',
  'updatedAt': null,
  if (retired != null) 'revision': 4,
  'isSuperseded': ?retired,
};

void main() {
  testWidgets(
    'offers replacement only with the new contract and hides retired activation',
    (tester) async {
      var selected = '';
      await tester.pumpWidget(
        MaterialApp(
          home: Scaffold(
            body: SingleChildScrollView(
              child: StudentPhysicalAccessSection(
                credentials: [
                  PhysicalAccessCredential.fromJson(
                    credentialJson('current', retired: false),
                  ),
                  PhysicalAccessCredential.fromJson(
                    credentialJson('retired', retired: true),
                  ),
                  PhysicalAccessCredential.fromJson(credentialJson('legacy')),
                ],
                accessOverride: null,
                isLoading: false,
                errorMessage: null,
                primaryColor: Colors.blue,
                onRefresh: () async {},
                onAddCredential: () {},
                onIssuePin: () {},
                onToggleCredential: (_) async {},
                onReplaceCredential: (credential) => selected = credential.id,
                onAllowAccess: () {},
                onBlockAccess: () {},
                onRemoveOverride: () {},
              ),
            ),
          ),
        ),
      );
      expect(find.byType(Switch), findsNWidgets(2));
      expect(find.text('Substituída'), findsOneWidget);
      final action = find.byTooltip('Substituir referência biométrica');
      expect(action, findsOneWidget);
      await tester.tap(action);
      expect(selected, 'current');
    },
  );

  testWidgets('requires explicit confirmation of the entered reference', (
    tester,
  ) async {
    String? sent;
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: BiometricReplacementDialog(
            source: PhysicalAccessCredential.fromJson(
              credentialJson('current', retired: false),
            ),
            submit: (reference, reason) async {
              sent = '$reference/$reason';
              return 'CREDENTIAL_BUSY';
            },
          ),
        ),
      ),
    );
    expect(
      find.text('Referência de origem a aposentar: synthetic-reference'),
      findsOneWidget,
    );
    final newReference = find.widgetWithText(
      TextField,
      'Nova referência biométrica',
    );
    expect(newReference, findsOneWidget);
    await tester.enterText(newReference, '  synthetic-new  ');
    await tester.tap(find.byType(DropdownButton<String>));
    await tester.pumpAndSettle();
    await tester.tap(find.text('Substituição').last);
    await tester.pumpAndSettle();
    final submit = find.widgetWithText(FilledButton, 'Confirmar substituição');
    expect(tester.widget<FilledButton>(submit).onPressed, isNull);
    final checkbox = find.byType(CheckboxListTile);
    await tester.ensureVisible(checkbox);
    await tester.tap(checkbox);
    await tester.pumpAndSettle();
    await tester.tap(submit);
    await tester.pumpAndSettle();
    expect(sent, 'synthetic-new/CredentialReplacement');
    expect(find.textContaining('Nenhuma digital é cadastrada'), findsOneWidget);
  });

  test('reuses operation ID after lost response and refreshes on success and stale state', () async {
    final attempts = <Map<String, dynamic>>[];
    var reads = 0;
    const headers = {'content-type': 'application/json'};
    final api = ApiClient(
      baseUrl: 'http://localhost:5137/',
      client: MockClient((request) async {
        if (request.method == 'POST') {
          expect(
            request.url.path,
            '/api/physical-access/credentials/student/synthetic-student/biometric-replacements',
          );
          final data = jsonDecode(request.body) as Map<String, dynamic>;
          attempts.add(data);
          if (attempts.length == 1) {
            throw http.ClientException('Synthetic response lost.');
          }
          if (attempts.length == 3) {
            return http.Response(
              '{"code":"STALE_CREDENTIAL"}',
              409,
              headers: headers,
            );
          }
          return http.Response(
            jsonEncode({
              'operationId': data['operationId'],
              'sourceCredentialId': 'current',
              'replacementCredentialId': 'successor',
            }),
            200,
            headers: headers,
          );
        }
        if (request.url.path.contains('/credentials/')) {
          reads++;
          return http.Response(
            jsonEncode([credentialJson('successor', retired: false)]),
            200,
            headers: headers,
          );
        }
        return http.Response('', 404);
      }),
    );
    addTearDown(api.close);
    final view = StudentDetailsViewModel(
      StudentsService(api),
      'synthetic-student',
    );
    addTearDown(view.dispose);
    final source = PhysicalAccessCredential.fromJson(
      credentialJson('current', retired: false),
    );
    expect(
      await view.replaceBiometricCredential(
        source,
        'synthetic-new',
        'CredentialReplacement',
      ),
      'RETRY',
    );
    expect(
      await view.replaceBiometricCredential(
        source,
        'synthetic-new',
        'CredentialReplacement',
      ),
      isNull,
    );
    expect(attempts[0], attempts[1]);
    expect(attempts[1]['expectedRevision'], 4);
    expect(attempts[1]['expectedIsActive'], isTrue);
    expect(reads, 1);
    final successor = view.physicalAccessCredentials.single;
    expect(
      await view.replaceBiometricCredential(
        successor,
        'synthetic-next',
        'CredentialReplacement',
      ),
      'STALE_CREDENTIAL',
    );
    expect(attempts[2]['operationId'], isNot(attempts[1]['operationId']));
    expect(reads, 2);
  });
}
