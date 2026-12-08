import 'package:flutter/material.dart';

/// Kontrole stranica za liste koje stranicu učitavaju sa servera.
class PageControls extends StatelessWidget {
  const PageControls({
    super.key,
    required this.page,
    required this.pageCount,
    required this.total,
    required this.onPage,
  });
  final int page, pageCount, total;
  final ValueChanged<int> onPage;
  @override
  Widget build(BuildContext context) => Padding(
    padding: const EdgeInsets.fromLTRB(20, 4, 20, 8),
    child: Row(
      children: [
        Expanded(
          child: Text(
            'Ukupno: $total',
            style: const TextStyle(color: Color(0xff777777)),
          ),
        ),
        IconButton(
          tooltip: 'Prethodna stranica',
          onPressed: page > 1 ? () => onPage(page - 1) : null,
          icon: const Icon(Icons.chevron_left),
        ),
        Text('Stranica $page od $pageCount'),
        IconButton(
          tooltip: 'Sljedeća stranica',
          onPressed: page < pageCount ? () => onPage(page + 1) : null,
          icon: const Icon(Icons.chevron_right),
        ),
      ],
    ),
  );
}
