import 'package:gymflow/core/network/api_client.dart';
import 'package:gymflow/features/auth/models/current_user_response.dart';
import 'package:gymflow/features/auth/models/login_response.dart';
import 'package:gymflow/features/auth/data/professor_response.dart';

class AuthService {
  const AuthService(this._apiClient);

  final ApiClient _apiClient;

  Future<void> activateStudentApp(String token, String password) async {
    await _apiClient.post(
      'api/students/app-activate',
      authenticated: false,
      body: {'token': token.trim(), 'password': password},
    );
  }

  Future<void> validateStudentAppInvite(String token) async {
    await _apiClient.post(
      'api/students/app-activate/validate',
      authenticated: false,
      body: {'token': token.trim()},
    );
  }

  Future<void> redeemStudentAccess(String token, String password) async {
    await _apiClient.post(
      'api/students/access-recovery/redeem',
      authenticated: false,
      body: {'token': token, 'password': password},
    );
  }

  Future<CurrentUserResponse> getCurrentUser() async {
    final response = await _apiClient.get('api/auth/me');

    if (response is! Map<String, dynamic>) {
      throw const FormatException('Invalid current user response.');
    }

    return CurrentUserResponse.fromJson(response);
  }

  Future<LoginResponse> login({
    required String email,
    required String password,
  }) async {
    final response = await _apiClient.post(
      'api/auth/login',
      authenticated: false,
      body: {'email': email, 'password': password},
    );

    if (response is! Map<String, dynamic>) {
      throw const FormatException('Invalid login response.');
    }

    return LoginResponse.fromJson(response);
  }

  Future<void> registerProfessor({
    required String name,
    required String email,
    required String password,
  }) async {
    await _apiClient.post(
      'api/auth/register',
      body: {'name': name.trim(), 'email': email.trim(), 'password': password},
    );
  }

  Future<List<ProfessorResponse>> getProfessors() async {
    final response = await _apiClient.get('api/auth/professors');

    if (response is! List) {
      throw const FormatException('Invalid professors response.');
    }

    return response
        .map((item) => ProfessorResponse.fromJson(item as Map<String, dynamic>))
        .toList();
  }
}
