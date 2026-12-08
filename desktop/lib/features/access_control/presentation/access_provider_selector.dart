import 'package:avelri_gestao/features/access_control/models/access_provider.dart';
import 'package:flutter/material.dart';

class AccessProviderSelector extends StatelessWidget {
  const AccessProviderSelector({
    required this.value,
    required this.onChanged,
    super.key,
  });

  final String value;
  final ValueChanged<String> onChanged;

  @override
  Widget build(BuildContext context) {
    return DropdownButtonFormField<String>(
      initialValue: value,
      decoration: const InputDecoration(labelText: 'Integração'),
      items: [
        for (final provider in AccessProvider.supported)
          DropdownMenuItem(value: provider.key, child: Text(provider.label)),
      ],
      onChanged: (selected) {
        if (selected != null) onChanged(selected);
      },
    );
  }
}
