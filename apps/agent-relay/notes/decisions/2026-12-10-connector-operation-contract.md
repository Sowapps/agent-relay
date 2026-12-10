# Contrat d’opérations des connecteurs

Décision du 10 décembre 2026. Florent demande la parité avec Pilotage AP via GitHub, la réutilisation des opérations existantes et un contrat de communication commun. Il précise que les commandes déclarées disponibles à la session doivent aussi être accessibles par ce contrat.

Le registre des opérations de projet est la référence pour les identifiants, les révisions, les schémas et le routage. La découverte et l’appel sont communs aux connecteurs. L’hôte authentifie le participant lié au projet et applique les capacités existantes à chaque appel. Le contrat de messagerie durable reste distinct et conserve les boîtes, accusés et identifiants de demande existants.

GitHub transporte une enveloppe JSON dans une issue privée dédiée et publie le résultat dans le mécanisme de réponse existant. L’activation est explicite et datée. Les auteurs GitHub sont contrôlés, mais leur autorité opérationnelle est celle du participant configuré. Le dépôt reçoit potentiellement le même contenu que le MCP, y compris des diagnostics, sorties et extraits de terminal. Ses lecteurs doivent être habilités à consulter ce contenu. Les clés locales et les opérations d’administration de l’hôte ne font pas partie du contrat.

Un identifiant de commentaire métier déduplique la soumission par canal. Les identifiants de session et de demande conservent leur sémantique actuelle. Après interruption entre l’appel et l’enregistrement de sa réponse, le connecteur expose l’incertitude et ne renvoie pas l’appel. Le client réconcilie l’état via les opérations ordinaires. La publication garde son mécanisme existant de réconciliation, son budget HTTP et ses délais de reprise.

Une liste de commandes GitHub séparée divergerait au prochain ajout. Un ACL GitHub séparé contredirait les droits du projet. Les opérations purement MCP, comme la négociation du protocole stdio, restent à l’adaptateur.

Acceptation. Découvrir les mêmes révisions et appeler les opérations autorisées depuis un chat sur un projet isolé. Vérifier session, message, commande déclarée, fichier, approbation, diagnostic et attribution de droits. Vérifier le refus hors projet, la révision invalide, le doublon et l’incertitude après interruption. Conserver les preuves séparément pour le simulateur et pour le vrai chat.
