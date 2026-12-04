import 'package:gymflow/core/network/api_client.dart';
import 'package:gymflow/features/students/models/paged_students_response.dart';
import 'package:gymflow/features/students/models/student_summary.dart';

class StudentsService {
  const StudentsService(this._apiClient);

  final ApiClient _apiClient;

  Future<({String token, DateTime expiresAt})> issueAccessRecovery(
    String studentId,
  ) async {
    final response = await _apiClient.post(
      'api/students/$studentId/access-recovery',
      body: const {},
    );
    if (response is! Map ||
        response['token'] is! String ||
        response['expiresAt'] is! String) {
      throw const FormatException('Invalid access recovery response.');
    }
    final token = response['token'] as String;
    if (token.isEmpty) {
      throw const FormatException('Invalid access recovery response.');
    }
    return (
      token: token,
      expiresAt: DateTime.parse(response['expiresAt'] as String),
    );
  }

  Future<PagedStudentsResponse> getStudents({
    String? search,
    bool? isActive,
    int page = 1,
    int pageSize = 20,
  }) async {
    final normalizedSearch = search?.trim();

    final queryParameters = <String, String>{
      'page': page.toString(),
      'pageSize': pageSize.toString(),
      if (normalizedSearch != null && normalizedSearch.isNotEmpty)
        'search': normalizedSearch,
      if (isActive != null) 'isActive': isActive.toString(),
    };

    final query = Uri(queryParameters: queryParameters).query;

    final response = await _apiClient.get('api/students?$query');

    if (response is! Map) {
      throw const FormatException('Invalid students response.');
    }

    return PagedStudentsResponse.fromJson(Map<String, dynamic>.from(response));
  }

  Future<void> createStudent({
    required String name,
    String? email,
    String? phone,
    DateTime? birthDate,
  }) async {
    final normalizedPhone = phone?.trim();

    await _apiClient.post(
      'api/students',
      body: {
        'name': name.trim(),
        'email': _optionalText(email),
        'phone': normalizedPhone == null || normalizedPhone.isEmpty
            ? null
            : normalizedPhone,
        'birthDate': birthDate == null ? null : _formatDateOnly(birthDate),
      },
    );
  }

  String _formatDateOnly(DateTime date) {
    final year = date.year.toString().padLeft(4, '0');
    final month = date.month.toString().padLeft(2, '0');
    final day = date.day.toString().padLeft(2, '0');

    return '$year-$month-$day';
  }

  String? _optionalText(String? value) {
    final normalized = value?.trim();
    return normalized == null || normalized.isEmpty ? null : normalized;
  }

  Future<StudentSummary> getStudentById(String studentId) async {
    final response = await _apiClient.get('api/students/$studentId');

    if (response is! Map) {
      throw const FormatException('Invalid student response.');
    }

    return StudentSummary.fromJson(Map<String, dynamic>.from(response));
  }

  Future<({String? token, DateTime? expiresAt})> setAppAccess({
    required String studentId,
    required bool enabled,
    String? email,
  }) async {
    final normalizedEmail = email?.trim().toLowerCase();
    final response = await _apiClient.post(
      'api/students/$studentId/app-access',
      body: {
        'enabled': enabled,
        if (normalizedEmail != null && normalizedEmail.isNotEmpty)
          'email': normalizedEmail,
      },
    );

    if (response is! Map) {
      throw const FormatException('Invalid app access response.');
    }

    final responseBody = Map<String, dynamic>.from(response);
    final token = responseBody['token'];
    final expiresAt = responseBody['expiresAt'];
    if (token != null && token is! String) {
      throw const FormatException('Invalid app access token response.');
    }
    if (expiresAt != null && expiresAt is! String) {
      throw const FormatException('Invalid app access expiration response.');
    }

    return (
      token: token as String?,
      expiresAt: expiresAt == null ? null : DateTime.parse(expiresAt as String),
    );
  }

  Future<StudentSummary> getMe() async {
    final response = await _apiClient.get('api/students/me');

    if (response is! Map) {
      throw const FormatException('Invalid student profile response.');
    }

    return StudentSummary.fromJson(Map<String, dynamic>.from(response));
  }

  Future<void> updateStudent({
    required String studentId,
    required String name,
    String? email,
    String? phone,
    DateTime? birthDate,
  }) async {
    final normalizedPhone = phone?.trim();

    await _apiClient.put(
      'api/students/$studentId',
      body: {
        'name': name.trim(),
        'email': _optionalText(email),
        'phone': normalizedPhone == null || normalizedPhone.isEmpty
            ? null
            : normalizedPhone,
        'birthDate': birthDate == null ? null : _formatDateOnly(birthDate),
      },
    );
  }

  Future<void> updateStudentStatus({
    required String studentId,
    required bool isActive,
  }) async {
    await _apiClient.patch(
      'api/students/$studentId/status',
      body: {'isActive': isActive},
    );
  }
}
