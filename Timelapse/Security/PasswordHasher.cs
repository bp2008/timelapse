using System;
using System.Security.Cryptography;
using System.Text;

namespace Timelapse.Security
{
	/// <summary>
	/// PBKDF2-HMAC-SHA256 password hashing.  Stored format: <c>pbkdf2-sha256$iterations$saltBase64$hashBase64</c>.
	/// </summary>
	public static class PasswordHasher
	{
		private const string Scheme = "pbkdf2-sha256";
		private const int Iterations = 600_000;
		private const int SaltBytes = 16;
		private const int HashBytes = 32;
		/// <summary>Longest password accepted, to bound hashing cost.</summary>
		public const int MaxPasswordLength = 256;

		/// <summary>Hashes a password with a new random salt.</summary>
		public static string Hash(string password)
		{
			if (password == null)
				throw new ArgumentNullException(nameof(password));
			byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
			byte[] hash = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, HashBytes);
			return Scheme + "$" + Iterations + "$" + Convert.ToBase64String(salt) + "$" + Convert.ToBase64String(hash);
		}

		/// <summary>Verifies a password against a stored hash in constant time.  Returns false for malformed hashes.</summary>
		public static bool Verify(string password, string stored)
		{
			if (password == null || string.IsNullOrEmpty(stored) || password.Length > MaxPasswordLength)
				return false;
			string[] parts = stored.Split('$');
			if (parts.Length != 4 || parts[0] != Scheme)
				return false;
			if (!int.TryParse(parts[1], out int iterations) || iterations < 10_000 || iterations > 10_000_000)
				return false;
			byte[] salt, expected;
			try
			{
				salt = Convert.FromBase64String(parts[2]);
				expected = Convert.FromBase64String(parts[3]);
			}
			catch (FormatException)
			{
				return false;
			}
			if (expected.Length < 16 || expected.Length > 64)
				return false;
			byte[] actual = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, expected.Length);
			return CryptographicOperations.FixedTimeEquals(actual, expected);
		}

		/// <summary>
		/// Generates a random password that is easy to type: 4 groups of 5 characters from an unambiguous alphabet (~100 bits).
		/// </summary>
		public static string GenerateRandomPassword()
		{
			const string alphabet = "abcdefghjkmnpqrstuvwxyzACDEFGHJKLMNPQRTUVWXY23456789";
			StringBuilder sb = new StringBuilder();
			for (int g = 0; g < 4; g++)
			{
				if (g > 0)
					sb.Append('-');
				for (int i = 0; i < 5; i++)
					sb.Append(alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]);
			}
			return sb.ToString();
		}
	}
}
