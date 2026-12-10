class PhysicalAccessCredential {
  const PhysicalAccessCredential({
    required this.id,
    required this.studentId,
    required this.type,
    required this.providerKey,
    required this.externalIdentifier,
    required this.isActive,
    required this.createdAt,
    required this.updatedAt,
    this.revision,
    this.isSuperseded = false,
  });

  final String id;
  final String studentId;
  final int type;
  final String providerKey;
  final String externalIdentifier;
  final bool isActive;
  final DateTime createdAt;
  final DateTime? updatedAt;
  final int? revision;
  final bool isSuperseded;

  bool get canReplace => type == 3 && revision != null && !isSuperseded;

  factory PhysicalAccessCredential.fromJson(
      Map<String, dynamic> json,
      ) {
    final updatedAtValue =
    json['updatedAt'] as String?;

    return PhysicalAccessCredential(
      id: json['id'] as String,
      studentId: json['studentId'] as String,
      type: json['type'] as int,
      providerKey: json['providerKey'] as String,
      externalIdentifier:
      json['externalIdentifier'] as String,
      isActive: json['isActive'] as bool,
      revision: json['revision'] as int?,
      isSuperseded: json['isSuperseded'] as bool? ?? false,
      createdAt: DateTime.parse(
        json['createdAt'] as String,
      ),
      updatedAt: updatedAtValue == null
          ? null
          : DateTime.parse(updatedAtValue),
    );
  }
}
