import 'package:avelri_gestao/features/access_control/models/access_provider.dart';
import 'package:avelri_gestao/features/access_control/presentation/access_provider_selector.dart';
import 'package:avelri_gestao/features/students/models/physical_access_credential.dart';
import 'package:avelri_gestao/features/students/presentation/student_physical_access_section.dart';
import 'package:flutter/material.dart';
import 'package:flutter_test/flutter_test.dart';

void main() {
  testWidgets('provider selection offers only the supported canonical key', (
    tester,
  ) async {
    String? selected;
    await tester.pumpWidget(
      MaterialApp(
        home: Scaffold(
          body: AccessProviderSelector(
            value: AccessProvider.toletusLiteNet2.key,
            onChanged: (value) => selected = value,
          ),
        ),
      ),
    );

    expect(find.byType(TextField), findsNothing);
    expect(find.text('Toletus LiteNet2'), findsOneWidget);
    await tester.tap(find.text('Toletus LiteNet2'));
    await tester.pumpAndSettle();
    expect(AccessProvider.supported, hasLength(1));
    expect(AccessProvider.supported.single.key, 'toletus-litenet2');
    await tester.tap(find.text('Toletus LiteNet2').last);
    await tester.pumpAndSettle();
    expect(selected, AccessProvider.toletusLiteNet2.key);
  });

  testWidgets(
    'legacy provider remains visible with its original label and status action',
    (tester) async {
      var toggled = false;
      await tester.pumpWidget(
        MaterialApp(
          home: Scaffold(
            body: SingleChildScrollView(
              child: StudentPhysicalAccessSection(
                credentials: [
                  PhysicalAccessCredential(
                    id: 'synthetic-credential',
                    studentId: 'synthetic-student',
                    type: 3,
                    providerKey: 'toletus',
                    externalIdentifier: 'synthetic-template',
                    isActive: true,
                    createdAt: DateTime.utc(2026),
                    updatedAt: null,
                  ),
                ],
                accessOverride: null,
                isLoading: false,
                errorMessage: null,
                primaryColor: Colors.blue,
                onRefresh: () async {},
                onAddCredential: () {},
                onIssuePin: () {},
                onToggleCredential: (_) async => toggled = true,
                onAllowAccess: () {},
                onBlockAccess: () {},
                onRemoveOverride: () {},
              ),
            ),
          ),
        ),
      );
      expect(find.text('Integração: Toletus'), findsOneWidget);
      expect(find.text('Integração: Toletus LiteNet2'), findsNothing);
      await tester.ensureVisible(find.byType(Switch));
      await tester.tap(find.byType(Switch));
      expect(toggled, isTrue);
    },
  );
}
