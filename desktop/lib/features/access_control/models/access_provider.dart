class AccessProvider {
  const AccessProvider({required this.key, required this.label});

  final String key;
  final String label;

  static const toletusLiteNet2 = AccessProvider(
    key: 'toletus-litenet2',
    label: 'Toletus LiteNet2',
  );

  static const supported = <AccessProvider>[toletusLiteNet2];

  static String labelFor(String key) {
    for (final provider in supported) {
      if (provider.key.toLowerCase() == key.toLowerCase()) {
        return provider.label;
      }
    }
    return switch (key.toLowerCase()) {
      'toletus' => 'Toletus',
      'controlid' => 'Control iD',
      'henry' => 'Henry',
      _ => key,
    };
  }
}
