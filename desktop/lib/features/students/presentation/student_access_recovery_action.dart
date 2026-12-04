import 'dart:async';

import 'package:avelri_gestao/core/network/api_exception.dart';
import 'package:avelri_gestao/features/students/data/students_service.dart';
import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:url_launcher/url_launcher.dart';

typedef RecoveryUrlLauncher = Future<bool> Function(Uri uri);

Future<bool> _launchRecoveryUrl(Uri uri) =>
    launchUrl(uri, mode: LaunchMode.externalApplication);

class StudentAccessRecoveryAction extends StatefulWidget {
  const StudentAccessRecoveryAction({
    required this.studentId,
    required this.studentName,
    required this.studentEmail,
    required this.studentsService,
    required this.baseUrl,
    this.launchRecoveryUrl = _launchRecoveryUrl,
    super.key,
  });

  final String studentId;
  final String studentName;
  final String? studentEmail;
  final StudentsService studentsService;
  final String baseUrl;
  final RecoveryUrlLauncher launchRecoveryUrl;

  @override
  State<StudentAccessRecoveryAction> createState() =>
      _StudentAccessRecoveryActionState();
}

class _StudentAccessRecoveryActionState
    extends State<StudentAccessRecoveryAction> {
  bool _issuing = false;

  Future<void> _issue() async {
    if (_issuing) return;
    final confirmed = await showDialog<bool>(
      context: context,
      builder: (dialogContext) {
        var identityConfirmed = false;
        return StatefulBuilder(
          builder: (dialogContext, setDialogState) => AlertDialog(
            title: const Text('Recuperar acesso?'),
            content: SingleChildScrollView(
              child: Column(
                mainAxisSize: MainAxisSize.min,
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  const Text(
                    'Confirme a identidade do destinatário antes de emitir o link. '
                    'Uma nova emissão invalida os links de recuperação anteriores.',
                  ),
                  const SizedBox(height: 12),
                  Text('Aluno: ${widget.studentName}'),
                  Text(
                    'E-mail: ${widget.studentEmail?.trim().isNotEmpty == true ? widget.studentEmail!.trim() : 'não informado'}',
                  ),
                  const SizedBox(height: 8),
                  CheckboxListTile(
                    contentPadding: EdgeInsets.zero,
                    value: identityConfirmed,
                    title: const Text('Confirmei a identidade do destinatário'),
                    onChanged: (value) =>
                        setDialogState(() => identityConfirmed = value == true),
                  ),
                ],
              ),
            ),
            actions: [
              TextButton(
                onPressed: () => Navigator.pop(dialogContext, false),
                child: const Text('Cancelar'),
              ),
              FilledButton(
                onPressed: identityConfirmed
                    ? () => Navigator.pop(dialogContext, true)
                    : null,
                child: const Text('Emitir link'),
              ),
            ],
          ),
        );
      },
    );
    if (!mounted || confirmed != true || _issuing) return;
    setState(() => _issuing = true);
    try {
      final result = await widget.studentsService.issueAccessRecovery(
        widget.studentId,
      );
      if (!mounted) return;
      await _share(result.token, result.expiresAt);
    } on ApiException catch (exception) {
      _showError(
        exception.statusCode == 404
            ? 'O aluno não está elegível para recuperação. Atualize os dados.'
            : exception.statusCode == 429
            ? 'Muitas tentativas. Aguarde antes de emitir outro link.'
            : 'Não foi possível emitir o link de recuperação.',
      );
    } on TimeoutException {
      _showError(
        'A solicitação demorou. Verifique antes de emitir outro link.',
      );
    } catch (_) {
      _showError('Não foi possível emitir o link de recuperação.');
    } finally {
      if (mounted) setState(() => _issuing = false);
    }
  }

  void _showError(String message) {
    if (!mounted) return;
    ScaffoldMessenger.of(context)
        .showSnackBar(SnackBar(content: Text(message)));
  }

  Future<void> _share(String token, DateTime expiresAt) async {
    final email = widget.studentEmail?.trim() ?? '';
    final link = Uri.parse(widget.baseUrl)
        .replace(path: '/recuperar-acesso', queryParameters: {'token': token})
        .toString();
    final expiry = expiresAt.toLocal();
    final formattedExpiry =
        '${expiry.day.toString().padLeft(2, '0')}/${expiry.month.toString().padLeft(2, '0')}/${expiry.year} '
        'às ${expiry.hour.toString().padLeft(2, '0')}:${expiry.minute.toString().padLeft(2, '0')}';
    final message =
        'Olá! Para redefinir sua senha de acesso ao Avelri, abra este link: $link\n\n'
        'O link é de uso único e válido até $formattedExpiry. '
        'A academia não define nem visualiza sua senha.';
    final emailUri = Uri(
      scheme: 'mailto',
      path: email,
      queryParameters: {
        'subject': 'Recuperação de acesso ao Avelri',
        'body': message,
      },
    );
    final whatsappUri = Uri.https('wa.me', '/', {'text': message});

    await showDialog<void>(
      context: context,
      builder: (dialogContext) => AlertDialog(
        title: const Text('Link de recuperação emitido'),
        content: SingleChildScrollView(
          child: Column(
            mainAxisSize: MainAxisSize.min,
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              const Text(
                'Compartilhe manualmente após confirmar o destinatário. '
                'O Admin não define nem visualiza a nova senha.',
              ),
              const SizedBox(height: 8),
              Text('Válido até $formattedExpiry.'),
              const SizedBox(height: 12),
              SelectableText(link),
              const SizedBox(height: 8),
              SelectableText(message),
            ],
          ),
        ),
        actions: [
          TextButton.icon(
            onPressed: email.isEmpty
                ? null
                : () => _open(dialogContext, emailUri, 'e-mail'),
            icon: const Icon(Icons.email_outlined),
            label: const Text('Abrir e-mail'),
          ),
          TextButton.icon(
            onPressed: () => _open(dialogContext, whatsappUri, 'WhatsApp'),
            icon: const Icon(Icons.chat_outlined),
            label: const Text('Abrir WhatsApp'),
          ),
          TextButton(
            onPressed: () => _copy(dialogContext, message),
            child: const Text('Copiar mensagem'),
          ),
          TextButton(
            onPressed: () => _copy(dialogContext, link),
            child: const Text('Copiar link'),
          ),
          TextButton(
            onPressed: () => Navigator.pop(dialogContext),
            child: const Text('Fechar'),
          ),
        ],
      ),
    );
  }

  Future<void> _open(
    BuildContext dialogContext,
    Uri uri,
    String channel,
  ) async {
    final opened = await widget.launchRecoveryUrl(uri);
    if (!dialogContext.mounted) return;
    if (opened) {
      Navigator.pop(dialogContext);
    } else {
      _showError('Não foi possível abrir $channel. Copie o link manualmente.');
    }
  }

  Future<void> _copy(BuildContext dialogContext, String value) async {
    await Clipboard.setData(ClipboardData(text: value));
    if (dialogContext.mounted) Navigator.pop(dialogContext);
  }

  @override
  Widget build(BuildContext context) => OutlinedButton.icon(
    onPressed: _issuing ? null : _issue,
    icon: _issuing
        ? const SizedBox.square(
            dimension: 18,
            child: CircularProgressIndicator(strokeWidth: 2),
          )
        : const Icon(Icons.lock_reset_outlined),
    label: Text(_issuing ? 'Emitindo…' : 'Recuperar acesso'),
  );
}
