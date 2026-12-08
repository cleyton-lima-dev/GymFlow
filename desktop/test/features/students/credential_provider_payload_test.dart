import 'dart:convert';

import 'package:avelri_gestao/core/network/api_client.dart';
import 'package:avelri_gestao/features/access_control/models/access_provider.dart';
import 'package:avelri_gestao/features/students/data/students_service.dart';
import 'package:flutter_test/flutter_test.dart';
import 'package:http/http.dart' as http;
import 'package:http/testing.dart';

void main() {
  test(
    'credential creation sends the same provider key as the device',
    () async {
      final provider = AccessProvider.toletusLiteNet2;
      final client = MockClient((request) async {
        expect(request.method, 'POST');
        expect(request.url.path, '/api/physical-access/credentials');
        final body = jsonDecode(request.body) as Map<String, dynamic>;
        expect(body['providerKey'], provider.key);
        expect(body['type'], 3);
        return http.Response(
          jsonEncode({
            'id': 'synthetic-credential',
            'studentId': 'synthetic-student',
            'type': body['type'],
            'providerKey': body['providerKey'],
            'externalIdentifier': body['externalIdentifier'],
            'isActive': true,
            'createdAt': '2026-12-04T00:00:00Z',
            'updatedAt': null,
          }),
          201,
          headers: {'content-type': 'application/json'},
        );
      });
      final apiClient = ApiClient(
        baseUrl: 'http://localhost:5137/',
        client: client,
      );
      final result = await StudentsService(apiClient)
          .createPhysicalAccessCredential(
            studentId: 'synthetic-student',
            type: 3,
            providerKey: provider.key,
            externalIdentifier: 'synthetic-template',
          );
      expect(result.providerKey, provider.key);
      apiClient.close();
    },
  );
}
