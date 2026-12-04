import 'dart:async';

import 'package:flutter/material.dart';
import 'package:go_router/go_router.dart';
import 'package:gymflow/core/network/api_exception.dart';
import 'package:gymflow/core/web/clear_activation_token.dart';
import 'package:gymflow/features/auth/data/auth_service.dart';
import 'package:http/http.dart' as http;

class RecoverAccessPage extends StatefulWidget {
  const RecoverAccessPage({
    required this.authService,
    required this.token,
    super.key,
  });

  final AuthService authService;
  final String token;

  @override
  State<RecoverAccessPage> createState() => _RecoverAccessPageState();
}

class _RecoverAccessPageState extends State<RecoverAccessPage> {
  final _formKey = GlobalKey<FormState>();
  final _passwordController = TextEditingController();
  final _confirmationController = TextEditingController();
  late String _token;
  bool _unavailable = false;
  bool _submitting = false;
  bool _completed = false;
  bool _obscurePassword = true;
  bool _obscureConfirmation = true;
  String? _error;

  @override
  void initState() {
    super.initState();
    _token = captureRecoveryToken(widget.token);
    clearRecoveryTokenFromAddressBar();
    _unavailable = !RegExp(r'^[0-9a-fA-F]{64}$').hasMatch(_token);
  }

  @override
  void dispose() {
    _passwordController.dispose();
    _confirmationController.dispose();
    _token = '';
    super.dispose();
  }

  Future<void> _submit() async {
    if (_submitting || _completed || _unavailable) return;
    if (!_formKey.currentState!.validate()) return;
    setState(() {
      _submitting = true;
      _error = null;
    });
    try {
      await widget.authService.redeemStudentAccess(
        _token,
        _passwordController.text,
      );
      if (!mounted) return;
      setState(() {
        _submitting = false;
        _completed = true;
        _token = '';
        _passwordController.clear();
        _confirmationController.clear();
      });
    } on ApiException catch (exception) {
      if (!mounted) return;
      setState(() {
        _submitting = false;
        if (exception.statusCode == 400 || exception.statusCode == 404) {
          _unavailable = true;
          _token = '';
          _passwordController.clear();
          _confirmationController.clear();
        } else if (exception.statusCode == 429) {
          _error = 'Muitas tentativas. Aguarde um pouco e tente novamente.';
        } else {
          _error = 'O serviço está indisponível. Tente novamente.';
        }
      });
    } on TimeoutException {
      if (!mounted) return;
      setState(() {
        _submitting = false;
        _error = 'A solicitação demorou mais que o esperado. Tente novamente.';
      });
    } on http.ClientException {
      if (!mounted) return;
      setState(() {
        _submitting = false;
        _error =
            'Não foi possível conectar ao servidor. Verifique sua conexão.';
      });
    } catch (_) {
      if (!mounted) return;
      setState(() {
        _submitting = false;
        _error = 'Não foi possível redefinir a senha. Tente novamente.';
      });
    }
  }

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final colors = theme.colorScheme;
    return Scaffold(
      body: SafeArea(
        child: Center(
          child: SingleChildScrollView(
            padding: const EdgeInsets.all(24),
            child: ConstrainedBox(
              constraints: const BoxConstraints(maxWidth: 460),
              child: Card(
                child: Padding(
                  padding: const EdgeInsets.all(28),
                  child: Column(
                    mainAxisSize: MainAxisSize.min,
                    crossAxisAlignment: CrossAxisAlignment.stretch,
                    children: [
                      Icon(
                        _completed
                            ? Icons.check_circle_outline
                            : _unavailable
                            ? Icons.link_off
                            : Icons.lock_reset_outlined,
                        size: 48,
                        color: _unavailable ? colors.error : colors.primary,
                      ),
                      const SizedBox(height: 16),
                      Text(
                        _completed
                            ? 'Senha redefinida'
                            : _unavailable
                            ? 'Link indisponível'
                            : 'Recuperar acesso',
                        textAlign: TextAlign.center,
                        style: theme.textTheme.headlineSmall,
                      ),
                      const SizedBox(height: 12),
                      if (_completed)
                        const Text(
                          'Sua senha foi redefinida. Entre com seu e-mail e a nova senha.',
                          textAlign: TextAlign.center,
                        )
                      else if (_unavailable)
                        const Text(
                          'Este link é inválido, expirou ou já foi utilizado. Solicite um novo link à academia.',
                          textAlign: TextAlign.center,
                        )
                      else ...[
                        const Text(
                          'Defina uma nova senha pessoal para acessar o Avelri.',
                          textAlign: TextAlign.center,
                        ),
                        const SizedBox(height: 22),
                        Form(
                          key: _formKey,
                          child: Column(
                            crossAxisAlignment: CrossAxisAlignment.stretch,
                            children: [
                              TextFormField(
                                key: const Key('recovery-password'),
                                controller: _passwordController,
                                obscureText: _obscurePassword,
                                autocorrect: false,
                                enableSuggestions: false,
                                autofillHints: const [
                                  AutofillHints.newPassword,
                                ],
                                decoration: InputDecoration(
                                  labelText: 'Nova senha',
                                  helperText: 'Use de 8 a 128 caracteres.',
                                  suffixIcon: IconButton(
                                    tooltip: _obscurePassword
                                        ? 'Mostrar senha'
                                        : 'Ocultar senha',
                                    onPressed: () => setState(
                                      () =>
                                          _obscurePassword = !_obscurePassword,
                                    ),
                                    icon: Icon(
                                      _obscurePassword
                                          ? Icons.visibility_outlined
                                          : Icons.visibility_off_outlined,
                                    ),
                                  ),
                                ),
                                validator: (value) {
                                  final length = value?.length ?? 0;
                                  if (length < 8) {
                                    return 'A senha precisa ter pelo menos 8 caracteres.';
                                  }
                                  if (length > 128) {
                                    return 'A senha pode ter no máximo 128 caracteres.';
                                  }
                                  return null;
                                },
                              ),
                              const SizedBox(height: 14),
                              TextFormField(
                                key: const Key('recovery-confirmation'),
                                controller: _confirmationController,
                                obscureText: _obscureConfirmation,
                                autocorrect: false,
                                enableSuggestions: false,
                                autofillHints: const [
                                  AutofillHints.newPassword,
                                ],
                                decoration: InputDecoration(
                                  labelText: 'Confirme a nova senha',
                                  suffixIcon: IconButton(
                                    tooltip: _obscureConfirmation
                                        ? 'Mostrar senha'
                                        : 'Ocultar senha',
                                    onPressed: () => setState(
                                      () => _obscureConfirmation =
                                          !_obscureConfirmation,
                                    ),
                                    icon: Icon(
                                      _obscureConfirmation
                                          ? Icons.visibility_outlined
                                          : Icons.visibility_off_outlined,
                                    ),
                                  ),
                                ),
                                validator: (value) =>
                                    value != _passwordController.text
                                    ? 'As senhas não coincidem.'
                                    : null,
                              ),
                            ],
                          ),
                        ),
                        if (_error != null) ...[
                          const SizedBox(height: 14),
                          Text(_error!, style: TextStyle(color: colors.error)),
                        ],
                        const SizedBox(height: 22),
                        FilledButton(
                          onPressed: _submitting ? null : _submit,
                          child: _submitting
                              ? const SizedBox.square(
                                  dimension: 20,
                                  child: CircularProgressIndicator(
                                    strokeWidth: 2,
                                  ),
                                )
                              : const Text('Redefinir senha'),
                        ),
                      ],
                      const SizedBox(height: 16),
                      TextButton(
                        onPressed: () => context.go('/login'),
                        child: Text(
                          _completed ? 'Ir para o login' : 'Voltar ao login',
                        ),
                      ),
                    ],
                  ),
                ),
              ),
            ),
          ),
        ),
      ),
    );
  }
}
