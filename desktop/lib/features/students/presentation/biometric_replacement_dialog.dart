import 'package:avelri_gestao/features/access_control/models/access_provider.dart';
import 'package:avelri_gestao/features/students/models/physical_access_credential.dart';
import 'package:flutter/material.dart';

class BiometricReplacementDialog extends StatefulWidget {
  const BiometricReplacementDialog({
    super.key,
    required this.source,
    required this.submit,
  });

  final PhysicalAccessCredential source;
  final Future<String?> Function(String reference, String reason) submit;

  @override
  State<BiometricReplacementDialog> createState() =>
      _BiometricReplacementDialogState();
}

class _BiometricReplacementDialogState
    extends State<BiometricReplacementDialog> {
  final _reference = TextEditingController();
  String? _reason;
  String? _error;
  bool _confirmed = false;
  bool _saving = false;

  @override
  void dispose() {
    _reference.dispose();
    super.dispose();
  }

  Future<void> _submit() async {
    setState(() {
      _saving = true;
      _error = null;
    });
    final code = await widget.submit(_reference.text.trim(), _reason!);
    if (!mounted) return;
    if (code == null ||
        code == 'STALE_CREDENTIAL' ||
        code == 'CREDENTIAL_SUPERSEDED') {
      Navigator.of(context).pop(code ?? 'SUCCESS');
      return;
    }
    setState(() {
      _saving = false;
      _error = switch (code) {
        'REFERENCE_UNAVAILABLE' =>
          'A referência informada não está disponível.',
        'SAME_REFERENCE' => 'Informe uma referência diferente da origem.',
        'CREDENTIAL_BUSY' => 'Credencial em atualização. Tente novamente.',
        'STUDENT_INELIGIBLE' =>
          'O aluno não está disponível para substituição.',
        'OPERATION_CONFLICT' =>
          'A intenção já está associada a outra operação.',
        'INVALID_REPLACEMENT' => 'Confira a referência e o motivo.',
        _ => 'Não foi possível confirmar o resultado. Você pode reenviar a mesma intenção.',
      };
    });
  }

  @override
  Widget build(BuildContext context) {
    final reference = _reference.text.trim();
    return PopScope(
      canPop: !_saving,
      child: AlertDialog(
        title: const Text('Substituir referência biométrica'),
        content: SizedBox(
          width: 480,
          child: SingleChildScrollView(
            child: Column(
              mainAxisSize: MainAxisSize.min,
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(
                  'Integração: ${AccessProvider.labelFor(widget.source.providerKey)}',
                ),
                Text(
                  'Referência de origem a aposentar: ${widget.source.externalIdentifier}',
                ),
                const Text(
                  'Esta ação troca apenas a referência no Avelri. '
                  'Nenhuma digital é cadastrada ou excluída no equipamento.',
                ),
                const SizedBox(height: 16),
                TextField(
                  controller: _reference,
                  enabled: !_saving,
                  maxLength: 200,
                  onChanged: (_) => setState(() => _confirmed = false),
                  decoration: const InputDecoration(
                    labelText: 'Nova referência biométrica',
                  ),
                ),
                DropdownButtonFormField<String>(
                  initialValue: _reason,
                  decoration: const InputDecoration(labelText: 'Motivo'),
                  items: [
                    if (widget.source.isActive) ...const [
                      DropdownMenuItem(
                        value: 'CredentialReplacement',
                        child: Text('Substituição'),
                      ),
                      DropdownMenuItem(
                        value: 'AdministrativeCorrection',
                        child: Text('Correção administrativa'),
                      ),
                    ],
                    const DropdownMenuItem(
                      value: 'LostCredential',
                      child: Text('Perda'),
                    ),
                    const DropdownMenuItem(
                      value: 'SecurityRevocation',
                      child: Text('Comprometimento'),
                    ),
                  ],
                  onChanged: _saving
                      ? null
                      : (value) => setState(() => _reason = value),
                ),
                CheckboxListTile(
                  contentPadding: EdgeInsets.zero,
                  value: _confirmed,
                  onChanged: _saving
                      ? null
                      : (value) => setState(() => _confirmed = value == true),
                  title: const Text(
                    'Conferi a nova referência e confirmo que pertence a este aluno.',
                  ),
                ),
                if (_error != null)
                  Text(
                    _error!,
                    style: TextStyle(
                      color: Theme.of(context).colorScheme.error,
                    ),
                  ),
              ],
            ),
          ),
        ),
        actions: [
          TextButton(
            onPressed: _saving ? null : () => Navigator.of(context).pop(),
            child: const Text('Cancelar'),
          ),
          FilledButton(
            onPressed:
                !_saving &&
                    reference.isNotEmpty &&
                    _reason != null &&
                    _confirmed
                ? _submit
                : null,
            child: Text(_saving ? 'Confirmando…' : 'Confirmar substituição'),
          ),
        ],
      ),
    );
  }
}
