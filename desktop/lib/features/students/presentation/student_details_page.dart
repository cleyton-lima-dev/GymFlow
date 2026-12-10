import 'package:flutter/material.dart';
import 'package:flutter/services.dart';
import 'package:go_router/go_router.dart';
import 'package:provider/provider.dart';
import 'package:avelri_gestao/app/session/session_controller.dart';
import 'package:avelri_gestao/app/session/erp_feature_controller.dart';
import 'package:avelri_gestao/features/plans/data/plans_service.dart';
import 'package:avelri_gestao/features/plans/models/plan_summary.dart';
import 'package:avelri_gestao/app/theme/branding_controller.dart';
import 'package:avelri_gestao/app/theme/semantic_colors.dart';
import 'package:avelri_gestao/app/theme/app_button_styles.dart';
import 'package:avelri_gestao/core/network/api_client.dart';
import 'package:avelri_gestao/features/students/data/students_service.dart';
import 'package:avelri_gestao/features/access_control/models/access_provider.dart';
import 'package:avelri_gestao/features/access_control/presentation/access_provider_selector.dart';
import 'package:avelri_gestao/features/students/presentation/student_details_view_model.dart';
import 'package:avelri_gestao/features/students/presentation/student_financial_history_section.dart';
import 'package:avelri_gestao/features/students/presentation/student_physical_access_section.dart';
import 'package:avelri_gestao/features/students/presentation/biometric_replacement_dialog.dart';
import 'package:avelri_gestao/features/students/presentation/student_invite_share_links.dart';
import 'package:avelri_gestao/features/students/presentation/student_access_recovery_action.dart';
import 'package:url_launcher/url_launcher.dart';

const _studentAppBaseUrl = String.fromEnvironment(
  'STUDENT_APP_URL',
  defaultValue: 'https://avelri.pages.dev',
);

typedef InviteUrlLauncher = Future<bool> Function(Uri uri);

Future<bool> _launchInviteUrl(Uri uri) =>
    launchUrl(uri, mode: LaunchMode.externalApplication);

class StudentDetailsPage extends StatelessWidget {
  const StudentDetailsPage({
    required this.studentId,
    this.launchInviteUrl = _launchInviteUrl,
    super.key,
  });

  final String studentId;
  final InviteUrlLauncher launchInviteUrl;

  @override
  Widget build(BuildContext context) {
    final gymId = context.watch<SessionController>().user?.gymId;
    final erpEnabled =
        gymId != null &&
        context.watch<ErpFeatureController>().isEnabledForGym(gymId);
    return ChangeNotifierProvider(
      key: ValueKey('$studentId-$erpEnabled'),
      create: (context) => StudentDetailsViewModel(
        StudentsService(context.read<ApiClient>()),
        studentId,
        erpEnabled: erpEnabled,
      )..load(),
      child: _StudentDetailsView(launchInviteUrl: launchInviteUrl),
    );
  }
}

class _StudentDetailsView extends StatelessWidget {
  const _StudentDetailsView({required this.launchInviteUrl});

  final InviteUrlLauncher launchInviteUrl;

  @override
  Widget build(BuildContext context) {
    final viewModel = context.watch<StudentDetailsViewModel>();
    final primaryColor = context
        .watch<BrandingController>()
        .branding
        .primaryColor;
    final theme = Theme.of(context);
    final colorScheme = theme.colorScheme;

    if (viewModel.isLoading && viewModel.student == null) {
      return const Center(child: CircularProgressIndicator());
    }

    if (viewModel.errorMessage != null && viewModel.student == null) {
      return _ErrorState(
        message: viewModel.errorMessage!,
        onRetry: viewModel.load,
      );
    }

    final student = viewModel.student;

    if (student == null) {
      return const SizedBox.shrink();
    }
    final hasPendingInvite = student.appAccessEnabled && student.userId == null;

    return SingleChildScrollView(
      padding: const EdgeInsets.all(30),
      child: ConstrainedBox(
        constraints: const BoxConstraints(maxWidth: 1050),
        child: Column(
          crossAxisAlignment: CrossAxisAlignment.start,
          children: [
            Row(
              children: [
                IconButton(
                  tooltip: 'Voltar',
                  onPressed: () => context.go('/students'),
                  icon: const Icon(Icons.arrow_back_rounded),
                ),
                const SizedBox(width: 8),
                Expanded(
                  child: Column(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Text(
                        'Detalhes do aluno',
                        style: TextStyle(
                          color: colorScheme.onSurface,
                          fontSize: 28,
                          fontWeight: FontWeight.w800,
                          letterSpacing: -0.5,
                        ),
                      ),
                      SizedBox(height: 7),
                      Text(
                        'Consulte os dados cadastrais e o status do aluno.',
                        style: TextStyle(
                          color: colorScheme.onSurfaceVariant,
                          fontSize: 14,
                        ),
                      ),
                    ],
                  ),
                ),
                Row(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    if (student.archivedAt == null || viewModel.erpEnabled)
                      student.archivedAt != null
                          ? FilledButton.icon(
                              onPressed: viewModel.isReactivating
                                  ? null
                                  : () => _showReactivateArchivedStudentDialog(
                                      context,
                                      viewModel,
                                    ),
                              icon: viewModel.isReactivating
                                  ? const SizedBox(
                                      width: 16,
                                      height: 16,
                                      child: CircularProgressIndicator(
                                        strokeWidth: 2,
                                      ),
                                    )
                                  : const Icon(Icons.restore_rounded),
                              label: const Text('Reativar aluno'),
                            )
                          : OutlinedButton.icon(
                              style: student.isActive
                                  ? AppButtonStyles.destructiveOutlined(context)
                                  : null,
                              onPressed: viewModel.isUpdatingStatus
                                  ? null
                                  : () async {
                                      final newStatus = !student.isActive;

                                      final confirmed = await showDialog<bool>(
                                        context: context,
                                        builder: (dialogContext) {
                                          return AlertDialog(
                                            title: Text(
                                              newStatus
                                                  ? 'Ativar aluno?'
                                                  : 'Inativar aluno?',
                                            ),
                                            content: Text(
                                              newStatus
                                                  ? 'O aluno voltará a ficar ativo no Avelri.'
                                                  : 'O aluno ficará inativo até ser reativado.',
                                            ),
                                            actions: [
                                              TextButton(
                                                onPressed: () {
                                                  Navigator.of(dialogContext)
                                                      .pop(false);
                                                },
                                                child: const Text('Cancelar'),
                                              ),
                                              FilledButton(
                                                style: newStatus
                                                    ? null
                                                    : AppButtonStyles.destructive(
                                                        dialogContext,
                                                      ),
                                                onPressed: () {
                                                  Navigator.of(dialogContext)
                                                      .pop(true);
                                                },
                                                child: Text(
                                                  newStatus
                                                      ? 'Ativar'
                                                      : 'Inativar',
                                                ),
                                              ),
                                            ],
                                          );
                                        },
                                      );

                                      if (confirmed != true ||
                                          !context.mounted) {
                                        return;
                                      }

                                      final success = await viewModel
                                          .updateStatus(newStatus);

                                      if (!context.mounted || !success) {
                                        return;
                                      }

                                      ScaffoldMessenger.of(
                                        context,
                                      ).showSnackBar(
                                        SnackBar(
                                          content: Text(
                                            newStatus
                                                ? 'Aluno ativado com sucesso.'
                                                : 'Aluno inativado com sucesso.',
                                          ),
                                        ),
                                      );
                                    },
                              icon: viewModel.isUpdatingStatus
                                  ? const SizedBox(
                                      width: 16,
                                      height: 16,
                                      child: CircularProgressIndicator(
                                        strokeWidth: 2,
                                      ),
                                    )
                                  : Icon(
                                      student.isActive
                                          ? Icons.block_outlined
                                          : Icons.check_circle_outline,
                                    ),
                              label: Text(
                                student.isActive
                                    ? 'Inativar aluno'
                                    : 'Ativar aluno',
                              ),
                            ),
                    const SizedBox(width: 12),
                    FilledButton.icon(
                      onPressed: () {
                        context.go('/students/${student.id}/edit');
                      },
                      icon: const Icon(Icons.edit_outlined),
                      label: const Text('Editar aluno'),
                    ),
                  ],
                ),
              ],
            ),
            const SizedBox(height: 26),
            Container(
              width: double.infinity,
              padding: const EdgeInsets.all(26),
              decoration: BoxDecoration(
                color: colorScheme.surface,
                borderRadius: BorderRadius.circular(18),
                border: Border.all(color: theme.dividerColor),
              ),
              child: Column(
                crossAxisAlignment: CrossAxisAlignment.start,
                children: [
                  Row(
                    children: [
                      CircleAvatar(
                        radius: 30,
                        backgroundColor: primaryColor.withValues(alpha: 0.10),
                        child: Text(
                          _initials(student.name),
                          style: TextStyle(
                            color: primaryColor,
                            fontSize: 16,
                            fontWeight: FontWeight.w800,
                          ),
                        ),
                      ),
                      const SizedBox(width: 16),
                      Expanded(
                        child: Column(
                          crossAxisAlignment: CrossAxisAlignment.start,
                          children: [
                            Text(
                              student.name,
                              style: TextStyle(
                                color: colorScheme.onSurface,
                                fontSize: 20,
                                fontWeight: FontWeight.w800,
                              ),
                            ),
                            const SizedBox(height: 5),
                            Text(
                              student.email,
                              style: TextStyle(
                                color: colorScheme.onSurfaceVariant,
                                fontSize: 13,
                              ),
                            ),
                          ],
                        ),
                      ),
                      _StatusBadge(isActive: student.isActive),
                    ],
                  ),
                  const SizedBox(height: 26),
                  Divider(color: theme.dividerColor),
                  const SizedBox(height: 24),
                  _SectionTitle(
                    icon: Icons.badge_outlined,
                    title: 'Dados cadastrais',
                    color: primaryColor,
                  ),
                  const SizedBox(height: 22),
                  Row(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Expanded(
                        child: _InfoItem(
                          label: 'Nome completo',
                          value: student.name,
                          icon: Icons.person_outline_rounded,
                        ),
                      ),
                      const SizedBox(width: 18),
                      Expanded(
                        child: _InfoItem(
                          label: 'E-mail',
                          value: student.email,
                          icon: Icons.mail_outline_rounded,
                        ),
                      ),
                    ],
                  ),
                  const SizedBox(height: 18),
                  Row(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Expanded(
                        child: _InfoItem(
                          label: 'Telefone',
                          value: student.phone ?? 'Não informado',
                          icon: Icons.phone_outlined,
                        ),
                      ),
                      const SizedBox(width: 18),
                      Expanded(
                        child: _InfoItem(
                          label: 'Data de nascimento',
                          value: student.birthDate == null
                              ? 'Não informada'
                              : _formatDate(student.birthDate!),
                          icon: Icons.calendar_month_outlined,
                        ),
                      ),
                    ],
                  ),
                  const SizedBox(height: 18),
                  Row(
                    crossAxisAlignment: CrossAxisAlignment.start,
                    children: [
                      Expanded(
                        child: _InfoItem(
                          label: 'Status',
                          value: student.isActive
                              ? 'Aluno ativo'
                              : 'Aluno inativo',
                          icon: student.isActive
                              ? Icons.check_circle_outline_rounded
                              : Icons.block_rounded,
                        ),
                      ),
                      const SizedBox(width: 18),
                      Expanded(
                        child: _InfoItem(
                          label: 'Cadastrado em',
                          value: _formatDate(student.createdAt),
                          icon: Icons.event_available_outlined,
                        ),
                      ),
                    ],
                  ),
                ],
              ),
            ),
            const SizedBox(height: 22),

            Card(
              child: Padding(
                padding: const EdgeInsets.all(20),
                child: Column(
                  crossAxisAlignment: CrossAxisAlignment.start,
                  children: [
                    const Text(
                      'Acesso ao aplicativo',
                      style: TextStyle(
                        fontSize: 17,
                        fontWeight: FontWeight.bold,
                      ),
                    ),
                    const SizedBox(height: 8),
                    const Text(
                      'O aluno precisa de um e-mail válido. Após receber o convite, ele cria a própria senha. O Admin não define nem visualiza essa senha. A liberação também respeita as regras de matrícula ativa configuradas para a academia.',
                    ),
                    const SizedBox(height: 8),
                    Text(
                      student.appAccessEnabled
                          ? (student.userId == null
                                ? 'Convite pendente de ativação'
                                : 'Acesso habilitado')
                          : 'Acesso desabilitado',
                    ),
                    const SizedBox(height: 12),
                    FilledButton(
                      onPressed:
                          viewModel.isUpdatingAppAccess ||
                              student.archivedAt != null
                          ? null
                          : () async {
                              final enabling =
                                  !student.appAccessEnabled || hasPendingInvite;
                              String? email;
                              if (enabling &&
                                  !_isValidStudentEmail(student.email)) {
                                email = await _showAppAccessEmailDialog(
                                  context,
                                  initialEmail: student.email,
                                );
                                if (email == null || !context.mounted) return;
                              }

                              final result = await viewModel.setAppAccess(
                                enabling,
                                email: email,
                              );
                              if (!context.mounted) return;
                              if (!result.succeeded) {
                                ScaffoldMessenger.of(context).showSnackBar(
                                  SnackBar(
                                    content: Text(
                                      viewModel.appAccessErrorMessage ?? 'Não foi possível alterar o acesso ao aplicativo.',
                                    ),
                                    backgroundColor: colorScheme.error,
                                  ),
                                );
                                return;
                              }

                              if (result.token != null) {
                                final token = result.token!;
                                final inviteEmail =
                                    viewModel.student?.email.trim() ??
                                    student.email.trim();
                                final inviteLink = Uri.parse(_studentAppBaseUrl)
                                    .replace(
                                      path: '/ativar',
                                      queryParameters: {'token': token},
                                    )
                                    .toString();
                                final emailLink = StudentInviteShareLinks.email(
                                  email: inviteEmail,
                                  inviteLink: inviteLink,
                                );
                                final whatsappLink =
                                    StudentInviteShareLinks.whatsapp(
                                      email: inviteEmail,
                                      inviteLink: inviteLink,
                                    );

                                await showDialog<void>(
                                  context: context,
                                  builder: (dialogContext) {
                                    Future<void> openInviteChannel(
                                      Uri uri,
                                      String channel,
                                    ) async {
                                      final opened = await launchInviteUrl(uri);
                                      if (!dialogContext.mounted) return;
                                      if (!opened) {
                                        ScaffoldMessenger.of(
                                          context,
                                        ).showSnackBar(
                                          SnackBar(
                                            content: Text(
                                              'Não foi possível abrir $channel. Copie o convite para compartilhar manualmente.',
                                            ),
                                            backgroundColor: colorScheme.error,
                                          ),
                                        );
                                        return;
                                      }
                                      Navigator.pop(dialogContext);
                                    }

                                    return AlertDialog(
                                      title: const Text(
                                        'Convite para o aplicativo',
                                      ),
                                      content: Column(
                                        mainAxisSize: MainAxisSize.min,
                                        crossAxisAlignment:
                                            CrossAxisAlignment.start,
                                        children: [
                                          const Text(
                                            'Escolha um canal. A mensagem será preparada para revisão; o envio não é automático. O convite vale por 24 horas.',
                                          ),
                                          const SizedBox(height: 12),
                                          SelectableText(inviteLink),
                                        ],
                                      ),
                                      actions: [
                                        TextButton.icon(
                                          onPressed: () => openInviteChannel(
                                            emailLink,
                                            'o aplicativo de e-mail',
                                          ),
                                          icon: const Icon(
                                            Icons.email_outlined,
                                          ),
                                          label: const Text('Abrir e-mail'),
                                        ),
                                        TextButton.icon(
                                          onPressed: () => openInviteChannel(
                                            whatsappLink,
                                            'o WhatsApp',
                                          ),
                                          icon: const Icon(Icons.chat_outlined),
                                          label: const Text('Abrir WhatsApp'),
                                        ),
                                        TextButton(
                                          onPressed: () async {
                                            await Clipboard.setData(
                                              ClipboardData(text: inviteLink),
                                            );
                                            if (dialogContext.mounted) {
                                              Navigator.pop(dialogContext);
                                            }
                                          },
                                          child: const Text('Copiar convite'),
                                        ),
                                        TextButton(
                                          onPressed: () =>
                                              Navigator.pop(dialogContext),
                                          child: const Text('Fechar'),
                                        ),
                                      ],
                                    );
                                  },
                                );
                              }
                              if (!context.mounted) return;
                              ScaffoldMessenger.of(context).showSnackBar(
                                SnackBar(
                                  content: Text(
                                    enabling
                                        ? result.token == null
                                              ? 'Acesso ao aplicativo habilitado.'
                                              : 'Convite emitido. O aluno deve definir a própria senha.'
                                        : 'Acesso ao aplicativo desabilitado.',
                                  ),
                                ),
                              );
                            },
                      child: viewModel.isUpdatingAppAccess
                          ? const SizedBox(
                              width: 18,
                              height: 18,
                              child: CircularProgressIndicator(strokeWidth: 2),
                            )
                          : Text(
                              hasPendingInvite
                                  ? 'Reemitir convite'
                                  : student.appAccessEnabled
                                  ? 'Desabilitar acesso'
                                  : 'Habilitar acesso',
                            ),
                    ),
                    if (student.isActive &&
                        student.archivedAt == null &&
                        student.appAccessEnabled &&
                        student.userId != null) ...[
                      const SizedBox(height: 8),
                      StudentAccessRecoveryAction(
                        studentId: student.id,
                        studentName: student.name,
                        studentEmail: student.email,
                        studentsService: StudentsService(
                          context.read<ApiClient>(),
                        ),
                        baseUrl: _studentAppBaseUrl,
                        launchRecoveryUrl: launchInviteUrl,
                      ),
                    ],
                    if (hasPendingInvite) ...[
                      const SizedBox(height: 8),
                      OutlinedButton.icon(
                        onPressed:
                            viewModel.isUpdatingAppAccess ||
                                student.archivedAt != null
                            ? null
                            : () async {
                                final confirmed = await showDialog<bool>(
                                  context: context,
                                  builder: (dialogContext) => AlertDialog(
                                    title: const Text('Revogar convite?'),
                                    content: const Text(
                                      'O convite deixará de funcionar imediatamente. O cadastro do aluno será mantido e você poderá emitir outro convite depois.',
                                    ),
                                    actions: [
                                      TextButton(
                                        onPressed: () =>
                                            Navigator.pop(dialogContext, false),
                                        child: const Text('Manter convite'),
                                      ),
                                      FilledButton(
                                        onPressed: () =>
                                            Navigator.pop(dialogContext, true),
                                        child: const Text('Revogar convite'),
                                      ),
                                    ],
                                  ),
                                );
                                if (!context.mounted || confirmed != true) {
                                  return;
                                }

                                final result = await viewModel.setAppAccess(
                                  false,
                                );
                                if (!context.mounted) return;
                                ScaffoldMessenger.of(context).showSnackBar(
                                  SnackBar(
                                    content: Text(
                                      result.succeeded
                                          ? 'Convite revogado. O cadastro do aluno foi mantido.'
                                          : viewModel.appAccessErrorMessage ?? 'Não foi possível revogar o convite.',
                                    ),
                                    backgroundColor: result.succeeded
                                        ? null
                                        : colorScheme.error,
                                  ),
                                );
                              },
                        icon: const Icon(Icons.link_off_rounded),
                        label: const Text('Revogar convite'),
                      ),
                    ],
                  ],
                ),
              ),
            ),
            const SizedBox(height: 22),

            StudentPhysicalAccessSection(
              credentials: viewModel.physicalAccessCredentials,
              accessOverride: viewModel.physicalAccessOverride,
              isLoading: viewModel.isPhysicalAccessLoading,
              errorMessage: viewModel.physicalAccessErrorMessage,
              primaryColor: primaryColor,

              onRefresh: viewModel.loadPhysicalAccess,

              onReplaceCredential: student.isActive && student.archivedAt == null
                  ? (credential) async {
                      final result = await showDialog<String>(
                        context: context,
                        barrierDismissible: false,
                        builder: (_) => BiometricReplacementDialog(
                          source: credential,
                          submit: (reference, reason) => viewModel
                              .replaceBiometricCredential(credential, reference, reason),
                        ),
                      );
                      if (!context.mounted || result == null) return;
                      ScaffoldMessenger.of(context).showSnackBar(SnackBar(
                        content: Text(result == 'SUCCESS'
                            ? 'Referência biométrica substituída.'
                            : 'A credencial mudou. Revise a lista e confirme novamente.'),
                      ));
                    }
                  : null,
              onAddCredential: () {
                _showAddPhysicalAccessCredentialDialog(context, viewModel);
              },
              onIssuePin: () async {
                final pin = await viewModel.issuePhysicalAccessPin();
                if (!context.mounted || pin == null) return;
                await showDialog<void>(
                  context: context,
                  builder: (dialogContext) => AlertDialog(
                    title: const Text('PIN emitido'),
                    content: Column(
                      mainAxisSize: MainAxisSize.min,
                      crossAxisAlignment: CrossAxisAlignment.start,
                      children: [
                        const Text(
                          'Anote o PIN agora. Ele não poderá ser consultado depois.',
                        ),
                        const SizedBox(height: 16),
                        SelectableText(
                          pin,
                          style: const TextStyle(fontSize: 28),
                        ),
                      ],
                    ),
                    actions: [
                      FilledButton(
                        onPressed: () => Navigator.of(dialogContext).pop(),
                        child: const Text('Concluir'),
                      ),
                    ],
                  ),
                );
              },

              onToggleCredential: (credential) async {
                final success = await viewModel
                    .updatePhysicalAccessCredentialStatus(
                      credentialId: credential.id,
                      isActive: !credential.isActive,
                    );

                if (!context.mounted || !success) {
                  return;
                }

                ScaffoldMessenger.of(context).showSnackBar(
                  SnackBar(
                    content: Text(
                      credential.isActive
                          ? 'Credencial desativada.'
                          : 'Credencial ativada.',
                    ),
                  ),
                );
              },

              onAllowAccess: () {
                _showPhysicalAccessOverrideDialog(context, viewModel, type: 1);
              },

              onBlockAccess: () {
                _showPhysicalAccessOverrideDialog(context, viewModel, type: 2);
              },

              onRemoveOverride: () async {
                final confirmed = await showDialog<bool>(
                  context: context,
                  builder: (dialogContext) => AlertDialog(
                    title: const Text('Remover exceção manual?'),
                    content: const Text(
                      'O acesso voltará a seguir as regras padrão da academia.',
                    ),
                    actions: [
                      TextButton(
                        onPressed: () => Navigator.of(dialogContext).pop(false),
                        child: const Text('Voltar'),
                      ),
                      FilledButton(
                        style: AppButtonStyles.destructive(dialogContext),
                        onPressed: () => Navigator.of(dialogContext).pop(true),
                        child: const Text('Remover exceção'),
                      ),
                    ],
                  ),
                );

                if (confirmed != true || !context.mounted) {
                  return;
                }

                final success = await viewModel.removePhysicalAccessOverride();

                if (!context.mounted || !success) {
                  return;
                }

                ScaffoldMessenger.of(context).showSnackBar(
                  const SnackBar(content: Text('Exceção manual removida.')),
                );
              },
            ),

            if (viewModel.erpEnabled) ...[
              const SizedBox(height: 22),
              StudentFinancialHistorySection(
                history: viewModel.financialHistory,
                isLoading: viewModel.isFinancialHistoryLoading,
                errorMessage: viewModel.financialHistoryErrorMessage,
                onRetry: viewModel.loadFinancialHistory,
                primaryColor: primaryColor,
              ),
            ],
          ],
        ),
      ),
    );
  }

  Future<void> _showAddPhysicalAccessCredentialDialog(
    BuildContext context,
    StudentDetailsViewModel viewModel,
  ) async {
    final identifierController = TextEditingController();

    var credentialType = 3;
    var providerKey = AccessProvider.toletusLiteNet2.key;

    final result = await showDialog<bool>(
      context: context,
      builder: (dialogContext) {
        return StatefulBuilder(
          builder: (context, setState) {
            return AlertDialog(
              title: const Text('Adicionar credencial'),
              content: SizedBox(
                width: 420,
                child: Column(
                  mainAxisSize: MainAxisSize.min,
                  children: [
                    DropdownButtonFormField<int>(
                      initialValue: credentialType,
                      decoration: const InputDecoration(
                        labelText: 'Tipo de credencial',
                      ),
                      items: const [
                        DropdownMenuItem(value: 1, child: Text('Cartão')),
                        DropdownMenuItem(value: 2, child: Text('QR Code')),
                        DropdownMenuItem(value: 3, child: Text('Biometria')),
                        DropdownMenuItem(
                          value: 4,
                          child: Text('Reconhecimento facial'),
                        ),
                        DropdownMenuItem(value: 99, child: Text('Outro')),
                      ],
                      onChanged: (value) {
                        if (value == null) {
                          return;
                        }

                        setState(() {
                          credentialType = value;
                        });
                      },
                    ),
                    const SizedBox(height: 16),
                    AccessProviderSelector(
                      value: providerKey,
                      onChanged: (selected) => setState(() {
                        providerKey = selected;
                      }),
                    ),
                    const SizedBox(height: 16),
                    TextField(
                      controller: identifierController,
                      decoration: const InputDecoration(
                        labelText: 'Identificador externo',
                        hintText: 'ID informado pela catraca',
                      ),
                    ),
                  ],
                ),
              ),
              actions: [
                TextButton(
                  onPressed: () {
                    Navigator.of(dialogContext).pop(false);
                  },
                  child: const Text('Cancelar'),
                ),
                FilledButton(
                  onPressed: () {
                    if (identifierController.text.trim().isEmpty) {
                      return;
                    }

                    Navigator.of(dialogContext).pop(true);
                  },
                  child: const Text('Adicionar'),
                ),
              ],
            );
          },
        );
      },
    );

    if (result != true || !context.mounted) {
      identifierController.dispose();
      return;
    }

    final success = await viewModel.createPhysicalAccessCredential(
      type: credentialType,
      providerKey: providerKey,
      externalIdentifier: identifierController.text,
    );

    identifierController.dispose();

    if (!context.mounted || !success) {
      return;
    }

    ScaffoldMessenger.of(context).showSnackBar(
      const SnackBar(content: Text('Credencial adicionada com sucesso.')),
    );
  }

  Future<void> _showPhysicalAccessOverrideDialog(
    BuildContext context,
    StudentDetailsViewModel viewModel, {
    required int type,
  }) async {
    final reasonController = TextEditingController();

    final isAllow = type == 1;

    final result = await showDialog<bool>(
      context: context,
      builder: (dialogContext) {
        return AlertDialog(
          title: Text(
            isAllow
                ? 'Liberar entrada manualmente'
                : 'Bloquear entrada manualmente',
          ),
          content: SizedBox(
            width: 420,
            child: TextField(
              controller: reasonController,
              maxLines: 3,
              decoration: InputDecoration(
                labelText: 'Motivo (opcional)',
                hintText: isAllow
                    ? 'Ex.: aluno realizará o pagamento após o treino'
                    : 'Ex.: bloqueio solicitado pela administração',
              ),
            ),
          ),
          actions: [
            TextButton(
              onPressed: () {
                Navigator.of(dialogContext).pop(false);
              },
              child: const Text('Cancelar'),
            ),
            FilledButton(
              style: isAllow
                  ? null
                  : AppButtonStyles.destructive(dialogContext),
              onPressed: () {
                Navigator.of(dialogContext).pop(true);
              },
              child: Text(isAllow ? 'Liberar' : 'Bloquear'),
            ),
          ],
        );
      },
    );

    if (result != true || !context.mounted) {
      reasonController.dispose();
      return;
    }

    final success = await viewModel.setPhysicalAccessOverride(
      type: type,
      reason: reasonController.text,
    );

    reasonController.dispose();

    if (!context.mounted || !success) {
      return;
    }

    ScaffoldMessenger.of(context).showSnackBar(
      SnackBar(
        content: Text(
          isAllow
              ? 'Entrada liberada manualmente.'
              : 'Entrada bloqueada manualmente.',
        ),
      ),
    );
  }

  static String _initials(String name) {
    final parts = name.trim().split(RegExp(r'\s+'));

    if (parts.isEmpty || parts.first.isEmpty) {
      return 'A';
    }

    if (parts.length == 1) {
      return parts.first[0].toUpperCase();
    }

    return '${parts.first[0]}${parts.last[0]}'.toUpperCase();
  }

  static String _formatDate(DateTime date) {
    final day = date.day.toString().padLeft(2, '0');
    final month = date.month.toString().padLeft(2, '0');

    return '$day/$month/${date.year}';
  }
}

class _InfoItem extends StatelessWidget {
  const _InfoItem({
    required this.label,
    required this.value,
    required this.icon,
  });

  final String label;
  final String value;
  final IconData icon;

  @override
  Widget build(BuildContext context) {
    final theme = Theme.of(context);
    final colorScheme = theme.colorScheme;
    return Container(
      padding: const EdgeInsets.all(17),
      decoration: BoxDecoration(
        color: colorScheme.surfaceContainerHighest,
        borderRadius: BorderRadius.circular(12),
        border: Border.all(color: theme.dividerColor),
      ),
      child: Row(
        children: [
          Icon(icon, size: 20, color: colorScheme.onSurfaceVariant),
          const SizedBox(width: 12),
          Expanded(
            child: Column(
              crossAxisAlignment: CrossAxisAlignment.start,
              children: [
                Text(
                  label,
                  style: TextStyle(
                    color: colorScheme.onSurfaceVariant,
                    fontSize: 11,
                    fontWeight: FontWeight.w600,
                  ),
                ),
                const SizedBox(height: 4),
                Text(
                  value,
                  overflow: TextOverflow.ellipsis,
                  style: TextStyle(
                    color: colorScheme.onSurface,
                    fontSize: 13,
                    fontWeight: FontWeight.w700,
                  ),
                ),
              ],
            ),
          ),
        ],
      ),
    );
  }
}

class _SectionTitle extends StatelessWidget {
  const _SectionTitle({
    required this.icon,
    required this.title,
    required this.color,
  });

  final IconData icon;
  final String title;
  final Color color;

  @override
  Widget build(BuildContext context) {
    final colorScheme = Theme.of(context).colorScheme;
    return Row(
      children: [
        Container(
          width: 38,
          height: 38,
          decoration: BoxDecoration(
            color: color.withValues(alpha: 0.10),
            borderRadius: BorderRadius.circular(10),
          ),
          child: Icon(icon, color: color, size: 20),
        ),
        const SizedBox(width: 12),
        Text(
          title,
          style: TextStyle(
            color: colorScheme.onSurface,
            fontSize: 16,
            fontWeight: FontWeight.w800,
          ),
        ),
      ],
    );
  }
}

class _StatusBadge extends StatelessWidget {
  const _StatusBadge({required this.isActive});

  final bool isActive;

  @override
  Widget build(BuildContext context) {
    final foreground = isActive
        ? AvelriSemanticColors.success
        : AvelriSemanticColors.error;

    final background = foreground.withValues(
      alpha: Theme.of(context).brightness == Brightness.dark ? 0.16 : 0.10,
    );

    return Container(
      padding: const EdgeInsets.symmetric(horizontal: 12, vertical: 7),
      decoration: BoxDecoration(
        color: background,
        borderRadius: BorderRadius.circular(30),
      ),
      child: Text(
        isActive ? 'Ativo' : 'Inativo',
        style: TextStyle(
          color: Theme.of(context).colorScheme.onSurface,
          fontSize: 11,
          fontWeight: FontWeight.w700,
        ),
      ),
    );
  }
}

class _ErrorState extends StatelessWidget {
  const _ErrorState({required this.message, required this.onRetry});

  final String message;
  final Future<void> Function() onRetry;

  @override
  Widget build(BuildContext context) {
    return Center(
      child: Padding(
        padding: const EdgeInsets.all(40),
        child: Column(
          mainAxisSize: MainAxisSize.min,
          children: [
            Icon(
              Icons.error_outline_rounded,
              color: Theme.of(context).colorScheme.error,
              size: 40,
            ),
            const SizedBox(height: 14),
            Text(message, textAlign: TextAlign.center),
            const SizedBox(height: 16),
            OutlinedButton(
              onPressed: onRetry,
              child: const Text('Tentar novamente'),
            ),
          ],
        ),
      ),
    );
  }
}

Future<void> _showReactivateArchivedStudentDialog(
  BuildContext context,
  StudentDetailsViewModel viewModel,
) async {
  final plansService = PlansService(context.read<ApiClient>());

  final plans = await plansService.getPlans(isActive: true);

  if (!context.mounted) return;

  if (plans.isEmpty) {
    ScaffoldMessenger.of(context).showSnackBar(
      const SnackBar(content: Text('Nenhum plano ativo disponível.')),
    );
    return;
  }

  PlanSummary selectedPlan = plans.first;
  DateTime startDate = DateTime.now();

  final confirmed = await showDialog<bool>(
    context: context,
    builder: (dialogContext) {
      return StatefulBuilder(
        builder: (context, setState) {
          return AlertDialog(
            title: const Text('Reativar aluno arquivado'),
            content: SizedBox(
              width: 380,
              child: Column(
                mainAxisSize: MainAxisSize.min,
                children: [
                  DropdownButtonFormField<PlanSummary>(
                    initialValue: selectedPlan,
                    decoration: const InputDecoration(labelText: 'Plano'),
                    items: plans
                        .map(
                          (plan) => DropdownMenuItem(
                            value: plan,
                            child: Text(plan.name),
                          ),
                        )
                        .toList(),
                    onChanged: (plan) {
                      if (plan == null) return;

                      setState(() {
                        selectedPlan = plan;
                      });
                    },
                  ),
                  const SizedBox(height: 18),
                  ListTile(
                    contentPadding: EdgeInsets.zero,
                    title: const Text('Data de início'),
                    subtitle: Text(_formatDialogDate(startDate)),
                    trailing: const Icon(Icons.calendar_month_outlined),
                    onTap: () async {
                      final selectedDate = await showDatePicker(
                        context: context,
                        initialDate: startDate,
                        firstDate: DateTime.now(),
                        lastDate: DateTime.now().add(const Duration(days: 365)),
                      );

                      if (selectedDate == null) return;

                      setState(() {
                        startDate = selectedDate;
                      });
                    },
                  ),
                ],
              ),
            ),
            actions: [
              TextButton(
                onPressed: () {
                  Navigator.of(dialogContext).pop(false);
                },
                child: const Text('Cancelar'),
              ),
              FilledButton(
                onPressed: () {
                  Navigator.of(dialogContext).pop(true);
                },
                child: const Text('Reativar'),
              ),
            ],
          );
        },
      );
    },
  );

  if (confirmed != true || !context.mounted) {
    return;
  }

  final success = await viewModel.reactivateArchivedStudent(
    planId: selectedPlan.id,
    startDate: startDate,
  );

  if (!context.mounted) return;

  ScaffoldMessenger.of(context).showSnackBar(
    SnackBar(
      content: Text(
        success
            ? 'Aluno reativado com sucesso.'
            : 'Não foi possível reativar o aluno.',
      ),
    ),
  );
}

String _formatDialogDate(DateTime date) {
  final day = date.day.toString().padLeft(2, '0');
  final month = date.month.toString().padLeft(2, '0');

  return '$day/$month/${date.year}';
}

bool _isValidStudentEmail(String email) =>
    RegExp(r'^[^@\s]+@[^@\s]+\.[^@\s]+$').hasMatch(email.trim());

Future<String?> _showAppAccessEmailDialog(
  BuildContext context, {
  String initialEmail = '',
}) => showDialog<String>(
  context: context,
  builder: (_) => _AppAccessEmailDialog(initialEmail: initialEmail),
);

class _AppAccessEmailDialog extends StatefulWidget {
  const _AppAccessEmailDialog({required this.initialEmail});

  final String initialEmail;

  @override
  State<_AppAccessEmailDialog> createState() => _AppAccessEmailDialogState();
}

class _AppAccessEmailDialogState extends State<_AppAccessEmailDialog> {
  final _formKey = GlobalKey<FormState>();
  late final TextEditingController _controller;

  @override
  void initState() {
    super.initState();
    _controller = TextEditingController(text: widget.initialEmail);
  }

  @override
  void dispose() {
    _controller.dispose();
    super.dispose();
  }

  void _continue() {
    if (_formKey.currentState!.validate()) {
      Navigator.of(context).pop(_controller.text.trim());
    }
  }

  @override
  Widget build(BuildContext context) => AlertDialog(
    title: const Text('E-mail para acesso ao aplicativo'),
    content: SizedBox(
      width: 380,
      child: Form(
        key: _formKey,
        child: TextFormField(
          controller: _controller,
          autofocus: true,
          keyboardType: TextInputType.emailAddress,
          decoration: const InputDecoration(
            labelText: 'E-mail do aluno',
            hintText: 'aluno@exemplo.com',
          ),
          validator: (value) {
            final candidate = value?.trim() ?? '';
            if (candidate.isEmpty) {
              return 'Informe o e-mail do aluno.';
            }
            if (!_isValidStudentEmail(candidate)) {
              return 'Informe um e-mail válido.';
            }
            return null;
          },
          onFieldSubmitted: (_) => _continue(),
        ),
      ),
    ),
    actions: [
      TextButton(
        onPressed: () => Navigator.of(context).pop(),
        child: const Text('Cancelar'),
      ),
      FilledButton(onPressed: _continue, child: const Text('Continuar')),
    ],
  );
}
